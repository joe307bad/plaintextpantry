#!/usr/bin/env bash
# Runs once on first start of the postgres volume.
set -euo pipefail

# Separate databases for PowerSync's bucket storage and for Keycloak.
psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" <<SQL
CREATE DATABASE "$PG_STORAGE_DB";
CREATE DATABASE keycloak;
SQL

# Application schema + the publication PowerSync replicates from.
psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" <<'SQL'
-- A pantry is the household everything belongs to: it has an owner (its
-- `user_id`, a Keycloak subject), a name, and a pantry_members row per person
-- in it, the owner included. Every other table carries the pantry_id its rows
-- belong to, and the sync rules (infra/docker/powersync/sync-config.yaml) hand
-- a device the rows of the pantries it is an approved member of.
CREATE TABLE pantries (
    id              uuid PRIMARY KEY,
    user_id         text NOT NULL,
    name            text NOT NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    -- The Walmart it shops at: its number, and its address to show.
    walmart_store   text NOT NULL DEFAULT '',
    walmart_address text NOT NULL DEFAULT ''
);

-- One row per person in a pantry. Postgres only ever sees Keycloak subjects,
-- so the email and name are kept here for the owner to recognise them by -
-- written by the server from the joiner's own token, never from what their
-- client asked for (Server/Db.buildCommand), since this is what an owner
-- reads before approving somebody. Joining is by scanning the owner's QR code, which lands
-- a 'pending' row; the owner approves it, and it becomes 'approved'.
CREATE TABLE pantry_members (
    id          uuid PRIMARY KEY,
    pantry_id   uuid NOT NULL,
    user_id     text NOT NULL,
    email       text NOT NULL DEFAULT '',
    name        text NOT NULL DEFAULT '',
    status      text NOT NULL DEFAULT 'pending',
    created_at  timestamptz NOT NULL DEFAULT now()
);

-- user_id is the Keycloak subject of whoever made the row; pantry_id is who
-- may see and change it.
CREATE TABLE recipes (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    title       text NOT NULL,
    body        text NOT NULL DEFAULT '',
    created_at  timestamptz NOT NULL DEFAULT now()
);

-- The app adds to the user's newest un-archived list and makes one when
-- they have none; archiving the current list is how a new one starts.
CREATE TABLE shopping_lists (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    name        text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    archived_at timestamptz
);

-- One row per ingredient line; `quantity` is text so "some" / "few" survive.
CREATE TABLE shopping_items (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    list_id     uuid NOT NULL,
    name        text NOT NULL,
    quantity    text NOT NULL DEFAULT '',
    unit        text NOT NULL DEFAULT '',
    done        integer NOT NULL DEFAULT 0,
    created_at  timestamptz NOT NULL DEFAULT now()
);

-- What the app calls the "Shopping list": links to things to buy, whose name
-- and price the server reads off the page (Server/Product.fs). What it calls
-- "Groceries" is shopping_lists and shopping_items, which had the name first.
CREATE TABLE purchase_lists (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    name        text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    archived_at timestamptz
);
CREATE TABLE purchases (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    list_id     uuid NOT NULL,
    url         text NOT NULL,
    name        text NOT NULL DEFAULT '',
    -- "1844.85", or '' when it isn't known; the currency is an ISO code.
    price       text NOT NULL DEFAULT '',
    currency    text NOT NULL DEFAULT '',
    -- 'pending' until the server has opened the link, then 'found' or 'failed'.
    status      text NOT NULL DEFAULT 'pending',
    done        integer NOT NULL DEFAULT 0,
    created_at  timestamptz NOT NULL DEFAULT now()
);

-- Amazon and Walmart products already looked up, so a link to one is not a
-- request to the shop every time. The server's own: belongs to no pantry, never synced.
CREATE TABLE shop_products (
    shop        text NOT NULL,
    product     text NOT NULL,
    name        text NOT NULL,
    price       text,
    currency    text,
    fetched_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (shop, product)
);

-- Every request made of a lookup service that charges for them, which is what
-- the limits on them are counted from (Server/Db.claimLookup). Never synced.
CREATE TABLE service_lookups (
    id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    service     text NOT NULL,
    shop        text NOT NULL,
    product     text NOT NULL,
    at          timestamptz NOT NULL DEFAULT now(),
    -- The HTTP status answered; 0 for no answer, NULL until there is one.
    status      integer
);
CREATE INDEX service_lookups_service_at ON service_lookups (service, at);

-- Where a pantry's home Walmart keeps each grocery, by its name in lower case:
-- the aisle ('' when the store doesn't say) and the product that was gone by.
-- Written by the server alone (Server/Aisles.fs), and synced like the rest.
CREATE TABLE aisles (
    id            uuid PRIMARY KEY,
    pantry_id     uuid NOT NULL,
    store_id      text NOT NULL,
    item          text NOT NULL,
    aisle         text NOT NULL,
    product       text NOT NULL,
    looked_up_at  timestamptz NOT NULL DEFAULT now(),
    UNIQUE (pantry_id, store_id, item)
);
CREATE INDEX aisles_store_item ON aisles (store_id, item);

-- An aisle somebody typed in themselves. In a table of its own, which no lookup
-- writes to, and it wins over whatever `aisles` has for the same thing. No
-- unique constraint: two devices offline may each have made one, and an upload
-- that can't be applied would jam the queue. The newest is the one that counts.
CREATE TABLE aisle_fixes (
    id          uuid PRIMARY KEY,
    pantry_id   uuid NOT NULL,
    user_id     text NOT NULL,
    store_id    text NOT NULL,
    item        text NOT NULL,
    aisle       text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX aisle_fixes_pantry_id ON aisle_fixes (pantry_id);

-- A menu is a grocery list's twin for recipes: a name, plus one
-- menu_recipes row per recipe added (the same recipe may be added twice).
-- No foreign keys, like the rest of the schema: rows arrive from the sync
-- upload queue in client order and deletes are cascaded by the app.
CREATE TABLE menus (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    name        text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    archived_at timestamptz
);

CREATE TABLE menu_recipes (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    menu_id     uuid NOT NULL,
    recipe_id   uuid NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

-- A side dish noted under a menu entry ("rice" under the curry). `done`
-- is checked off from the grocery list, which shows the current menu's
-- sides beneath its own items.
CREATE TABLE menu_sides (
    id              uuid PRIMARY KEY,
    user_id         text NOT NULL,
    pantry_id       uuid NOT NULL,
    menu_recipe_id  uuid NOT NULL,
    name            text NOT NULL,
    done            integer NOT NULL DEFAULT 0,
    created_at      timestamptz NOT NULL DEFAULT now()
);

-- A tag is a name a user gives a recipe ("quick", "Kaitlyn's fav"); one row
-- per name per user, with a recipe_tags row per recipe it is on. Names are
-- free text, and the app treats two that differ only in case as one tag.
CREATE TABLE tags (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    name        text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE recipe_tags (
    id          uuid PRIMARY KEY,
    user_id     text NOT NULL,
    pantry_id   uuid NOT NULL,
    recipe_id   uuid NOT NULL,
    tag_id      uuid NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX pantries_user_id ON pantries (user_id);
CREATE INDEX pantry_members_user_id ON pantry_members (user_id);
CREATE INDEX pantry_members_pantry_id ON pantry_members (pantry_id);
-- One membership per person per pantry: a second scan of the same code is not
-- a second request (the server's upload path relies on this).
CREATE UNIQUE INDEX pantry_members_pantry_user ON pantry_members (pantry_id, user_id);
CREATE INDEX recipes_user_id ON recipes (user_id);
CREATE INDEX shopping_lists_user_id ON shopping_lists (user_id);
CREATE INDEX shopping_items_user_id ON shopping_items (user_id);
CREATE INDEX shopping_items_list_id ON shopping_items (list_id);
CREATE INDEX menus_user_id ON menus (user_id);
CREATE INDEX menu_recipes_user_id ON menu_recipes (user_id);
CREATE INDEX menu_recipes_menu_id ON menu_recipes (menu_id);
CREATE INDEX menu_sides_user_id ON menu_sides (user_id);
CREATE INDEX menu_sides_menu_recipe_id ON menu_sides (menu_recipe_id);
CREATE INDEX tags_user_id ON tags (user_id);
CREATE INDEX recipe_tags_user_id ON recipe_tags (user_id);
CREATE INDEX recipe_tags_recipe_id ON recipe_tags (recipe_id);
CREATE INDEX recipe_tags_tag_id ON recipe_tags (tag_id);
CREATE INDEX recipes_pantry_id ON recipes (pantry_id);
CREATE INDEX shopping_lists_pantry_id ON shopping_lists (pantry_id);
CREATE INDEX shopping_items_pantry_id ON shopping_items (pantry_id);
CREATE INDEX purchase_lists_pantry_id ON purchase_lists (pantry_id);
CREATE INDEX purchases_pantry_id ON purchases (pantry_id);
CREATE INDEX purchases_list_id ON purchases (list_id);
CREATE INDEX menus_pantry_id ON menus (pantry_id);
CREATE INDEX menu_recipes_pantry_id ON menu_recipes (pantry_id);
CREATE INDEX menu_sides_pantry_id ON menu_sides (pantry_id);
CREATE INDEX tags_pantry_id ON tags (pantry_id);
CREATE INDEX recipe_tags_pantry_id ON recipe_tags (pantry_id);

CREATE PUBLICATION powersync FOR ALL TABLES;
SQL
