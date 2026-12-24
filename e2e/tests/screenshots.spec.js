// Six screenshots of the app on a phone, one per page, against the mock
// backend in ../mock. They are what the README shows, so they are checked in
// and this spec is how they are regenerated: `./e2e/run.sh`.
//
// Each page is waited on by something only the synced fixtures can put there,
// so a screenshot is never taken of a half-filled screen.

import { test, expect } from '@playwright/test';
import { featuredRecipeId } from '../mock/fixtures.js';

const shot = (page, name) => page.screenshot({ path: `screenshots/${name}.png` });

/// The app opens on a "waiting for your pantry" screen until the first sync
/// lands. Getting past it means the stream worked; everything else follows.
const synced = async (page) => {
  await expect(page.getByRole('link', { name: 'Focaccia' }).first()).toBeVisible({ timeout: 30_000 });
};

test.beforeEach(async ({ page }) => {
  // A failing mock shows up as an empty page and a useless timeout otherwise.
  page.on('pageerror', (err) => console.error('[page error]', err.message));
});

test('recipes', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await expect(page.getByRole('link', { name: 'Weeknight Beef Chili' })).toBeVisible();
  await shot(page, 'recipes');
});

test('recipe detail, Cooklang tab', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto(`/recipe/${featuredRecipeId}`);

  await page.getByRole('tab', { name: 'Cooklang' }).click();
  // CodeMirror mounts the text a tick after the tab switches.
  await expect(page.locator('.cm-content')).toContainText('@bread flour{500%g}');
  await shot(page, 'recipe-cooklang');
});

test('groceries', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/groceries');

  await expect(page.getByText('700 g baby potatoes')).toBeVisible();
  await shot(page, 'groceries');
});

test('shopping list', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/shopping-list');

  await expect(page.getByText('Total $199.49')).toBeVisible();
  await shot(page, 'shopping-list');
});

// Not a screenshot: the shopping list end to end, as far as a backend that
// opens no links can take it.
test('shopping list: add, edit, cross off, remove, archive', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/shopping-list');
  await expect(page.getByText('Total $199.49')).toBeVisible();

  const blank = page.getByLabel('Paste an Amazon or product link');
  await blank.fill('two mugs');
  await blank.press('Enter');
  await expect(page.getByText("That isn't a link")).toBeVisible();
  await blank.fill('Two Mugs https://mugs.test/two?ref=share');
  await blank.press('Enter');
  await expect(blank).toHaveValue('');

  const mugs = page.getByRole('listitem').filter({ hasText: 'mugs.test' });
  await expect(mugs).toContainText('looking it up');
  await expect(page.getByText('2 without a price')).toBeVisible();

  await page.getByRole('button', { name: 'Edit mugs.test/two' }).click();
  await page.getByLabel('Name', { exact: true }).fill('Two mugs');
  await page.getByLabel('Price', { exact: true }).fill('$1,030');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText('Total $1,229.49')).toBeVisible();

  // A tap on the name crosses it off, offers an Undo, and opens nothing.
  const box = page.getByLabel('Cross off Two mugs');
  const pages = page.context().pages().length;
  await mugs.getByText('Two mugs').click();
  await expect(box).toBeChecked();
  await expect(page.getByText('$174.99 not crossed off')).toBeVisible();
  await page.getByRole('button', { name: 'Undo' }).click();
  await expect(box).not.toBeChecked();
  await expect(page.getByRole('button', { name: 'Undo' })).toHaveCount(0);

  // Dragging it left is what shows the link; a tap then only closes it again.
  const drag = async (by) => {
    const at = await mugs.getByText('Two mugs').boundingBox();
    await page.mouse.move(at.x + 60, at.y + 8);
    await page.mouse.down();
    await page.mouse.move(at.x + 60 + by / 2, at.y + 8, { steps: 4 });
    await page.mouse.move(at.x + 60 + by, at.y + 8, { steps: 4 });
    await page.mouse.up();
  };
  const row = mugs.locator('.swipe-row');
  const left = async () => Math.round((await row.boundingBox()).x);
  const rest = await left();
  await drag(-20);
  await expect.poll(left).toBe(rest);
  await drag(-80);
  await expect.poll(left).toBe(rest - 88);
  const open = page.getByRole('link', { name: 'Open Two mugs' });
  await expect(open).toHaveAttribute('href', 'https://mugs.test/two?ref=share');
  await mugs.getByText('$1,030.00').click();
  await expect.poll(left).toBe(rest);
  await expect(box).not.toBeChecked();
  expect(page.context().pages().length).toBe(pages);

  await drag(-80);
  await expect.poll(left).toBe(rest - 88);
  await page.context().route('https://mugs.test/**', (route) => route.fulfill({ body: 'mugs' }));
  const [shop] = await Promise.all([page.waitForEvent('popup'), open.click()]);
  await expect(shop).toHaveURL('https://mugs.test/two?ref=share');
  await shop.close();
  await expect.poll(left).toBe(rest);

  await page.getByRole('button', { name: 'Remove Two mugs' }).click();
  await page.getByRole('button', { name: 'Remove', exact: true }).click();
  await expect(page.getByText('Total $199.49')).toBeVisible();

  await page.getByRole('button', { name: 'Archive' }).click();
  await page.getByRole('button', { name: 'Archive' }).last().click();
  await expect(page.getByText('Nothing on the list yet')).toBeVisible();

  // The groceries are another list, and still there - with their own Undo.
  await page.goto('/groceries');
  await page.getByText('700 g baby potatoes').click();
  await page.getByRole('button', { name: 'Undo' }).click();
  await expect(page.getByRole('button', { name: 'Undo' })).toHaveCount(0);
});

test('home Walmart: aisles, change, remove', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/groceries');
  const aisles = page.locator('[aria-label^="Aisle "]');
  await expect(aisles.first()).toBeVisible();
  // Under their aisles, in order, and still so after a reload.
  await page.getByLabel('Group by aisle').check();
  const headings = page.locator('section button[aria-expanded]');
  const names = ['Aisle A5', 'Aisle A9', 'Aisle A13', 'Aisle A25', 'Aisle A27', 'Aisle AP6', 'No aisle'];
  const shown = async () => (await headings.locator('span:first-child').allTextContents()).map((h) => h.replace(/ \(\d+\)$/, ''));
  const all = await shown();
  expect(all).toEqual(names.filter((n) => all.includes(n)));
  expect(all.length).toBeGreaterThan(3);

  // Shutting one hides its items; so does its box, which checks none of them.
  const potatoes = page.getByText('700 g baby potatoes');
  const heading = page.getByRole('button', { name: /Aisle A13/ });
  await heading.click();
  await expect(potatoes).toHaveCount(0);
  await heading.click();
  await expect(potatoes).toBeVisible();
  await page.getByLabel('Done with Aisle A13').check();
  await expect(potatoes).toHaveCount(0);
  await expect(heading.locator('span').first()).toHaveClass(/line-through/);
  await expect(page.getByRole('button', { name: 'Undo' })).toHaveCount(0);
  await page.reload();
  await expect(page.getByLabel('Done with Aisle A13')).toBeChecked();
  await expect(potatoes).toHaveCount(0);
  await page.getByLabel('Done with Aisle A13').uncheck();
  await expect(potatoes).toBeVisible();
  await page.getByLabel('Group by aisle').uncheck();
  await expect(headings).toHaveCount(0);

  // Correcting one: tap it, or from behind a row that shows none.
  await page.getByRole('button', { name: 'Change aisle A13 for baby potatoes' }).click();
  const field = page.getByLabel('Aisle for baby potatoes');
  await expect(field).toBeFocused();
  await field.fill('ap 7');
  await field.press('Enter');
  await expect(page.getByRole('button', { name: 'Change aisle AP7 for baby potatoes' })).toBeVisible();
  const thighs = page.locator('li', { hasText: '6 chicken thighs' });
  const at = await thighs.getByText('6 chicken thighs').boundingBox();
  await page.mouse.move(at.x + 120, at.y + 8);
  await page.mouse.down();
  await page.mouse.move(at.x - 30, at.y + 8, { steps: 8 });
  await page.mouse.up();
  await thighs.getByRole('button', { name: 'Aisle', exact: true }).click();
  await expect(page.getByLabel('Aisle for chicken thighs')).toBeFocused();
  await page.getByLabel('Aisle for chicken thighs').fill('f1');
  await page.getByRole('heading', { name: /^G-/ }).click();
  await expect(page.getByRole('button', { name: 'Change aisle F1 for chicken thighs' })).toBeVisible();
  // Kept over a reload; emptied, it is the store's again; Escape changes nothing.
  await page.reload();
  await page.getByRole('button', { name: 'Change aisle AP7 for baby potatoes' }).click();
  await field.fill('');
  await field.press('Enter');
  const potato = page.getByRole('button', { name: 'Change aisle A13 for baby potatoes' });
  await potato.click();
  await field.fill('zz');
  await field.press('Escape');
  await expect(potato).toBeVisible();

  await page.goto(`/recipe/${featuredRecipeId}`);
  await expect(page.locator('[aria-label="Aisle A9"]')).toBeVisible();
  await expect(page.getByText('not looked up').first()).toBeVisible();
  // Each has a spinner until its own answer is in, found or not.
  const asked = [];
  page.on('request', (r) => r.url().endsWith('/api/aisles') && asked.push(r.postDataJSON().item));
  await page.getByRole('button', { name: 'Retry missing' }).click();
  await expect(page.getByLabel('Looking for fine sea salt')).toBeVisible();
  await expect(page.locator('[aria-label="Aisle AP7"]')).toBeVisible();
  await expect(page.getByLabel('Looking for olive oil')).toBeVisible();
  await expect(page.getByRole('button', { name: /^Looking \(\d+ left\)$/ })).toBeDisabled();
  await expect(page.getByText('no aisle listed').first()).toBeVisible();
  await expect(page.getByLabel(/^Looking for/)).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Retry missing' })).toBeEnabled();
  expect(asked).toContain('olive oil');
  expect(asked).not.toContain('bread flour');

  // One set by hand where nothing was found, without leaving the recipe.
  await page.getByRole('button', { name: 'Set the aisle for olive oil' }).click();
  await page.getByLabel('Aisle for olive oil').fill('a14');
  await page.getByLabel('Aisle for olive oil').press('Enter');
  await expect(page.getByRole('button', { name: 'Change aisle A14 for olive oil' })).toBeVisible();

  await page.goto('/settings');
  await expect(page.getByText('100 Main St, Springfield')).toBeVisible();
  await page.getByRole('button', { name: 'Change' }).click();
  const zip = page.getByLabel('ZIP code, or city and state');
  await zip.fill('00000');
  await zip.press('Enter');
  await expect(page.getByText('No Walmart found there.')).toBeVisible();
  await zip.fill('62701');
  await page.getByRole('button', { name: 'Find' }).click();
  await expect(page.getByRole('button', { name: /200 Lake Rd/ })).toBeVisible();
  await page.getByRole('button', { name: /200 Lake Rd/ }).click();
  await expect(page.getByText('200 Lake Rd, Springfield, IL 62702')).toBeVisible();

  // The aisles were the other store's.
  await page.getByRole('button', { name: 'Remove', exact: true }).first().click();
  await expect(page.getByRole('button', { name: 'Pick a Walmart' })).toBeVisible();
  await page.goto('/groceries');
  await expect(page.getByText('700 g baby potatoes')).toBeVisible();
  await expect(aisles).toHaveCount(0);
});

test('menu', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/menu');

  await expect(page.getByRole('link', { name: 'Sheet-pan Chicken Thighs' })).toBeVisible();
  await shot(page, 'menu');
});

test('settings', async ({ page }) => {
  await page.goto('/');
  await synced(page);
  await page.goto('/settings');

  await expect(page.getByText('Dana Whitfield')).toBeVisible();
  // The QR code arrives a tick after the page: it is drawn to a data URL and
  // then set as the image's src, so until it lands the box says "Drawing…".
  await expect(page.getByRole('img', { name: /QR code for pantry/ })).toBeVisible();
  await shot(page, 'settings');
});
