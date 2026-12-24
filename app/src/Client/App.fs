module App

open System
open Browser.Dom
open Elmish
open Fable.Core
open Fable.Core.JsInterop
open Feliz
open Feliz.UseElmish
open Db

/// Tiny path router over the History API: "/recipe/<id>" <-> ["recipe"; "<id>"].
/// Back/forward fire `popstate`; in-app navigation pushes state and the
/// caller dispatches `UrlChanged` itself, so there is one source of truth.
module Router =
    let currentUrl () =
        window.location.pathname.Split('/')
        |> Array.filter ((<>) "")
        |> Array.map JS.decodeURIComponent
        |> List.ofArray

    let format (segments: string list) =
        "/" + (segments |> List.map JS.encodeURIComponent |> String.concat "/")

    let navigate segments =
        window.history.pushState (null, "", format segments)

    /// Like navigate, but doesn't leave a history entry (auth redirects).
    let replace segments =
        window.history.replaceState (null, "", format segments)

    let onUrlChanged (handler: string list -> unit) =
        window.addEventListener ("popstate", fun _ -> handler (currentUrl ()))

type Page =
    | RecipeList
    | RecipeDetail of id: string
    /// Built from recipes, or typed: `ShoppingList`s, in the data.
    | Groceries
    | Menu
    /// "Shopping list": links to things to buy, `PurchaseList`s in the data.
    | Purchases
    | Settings
    | Login
    | Terms
    | Privacy
    | NotFound

/// Pages anyone can read, signed in or not.
let private isPublic page =
    match page with
    | Login
    | Terms
    | Privacy -> true
    | _ -> false

/// Editable recipe fields, used by both the "New Recipe" modal and the detail page.
type RecipeForm = { Title: string; Body: string }

/// The views of a recipe on its page: the steps as written up, the Cooklang
/// they come from, or the tags on it.
type DetailTab =
    | RecipeTab
    | CooklangTab
    | TagsTab

/// A short message at the bottom of the screen. `Seq` lets a hide scheduled
/// for an earlier toast leave a newer one alone; `Leaving` keeps it mounted
/// while the exit animation plays. `Undo` is what a tap on the toast
/// un-checks, and is what makes the toast an "Undo" to tap at all.
type Toast = { Seq: int; Text: string; Leaving: bool; Undo: CheckedOff option }

/// Something just checked off, by id: a grocery, or a purchase.
and CheckedOff =
    | Grocery of string
    | Bought of string

/// What "Archive" puts away: the current grocery list, menu or shopping list.
/// Archiving is how a new one starts; the next add creates it.
type Archivable =
    | CurrentShoppingList
    | CurrentMenu
    | CurrentPurchaseList

/// A purchase being edited in place, its name and price as typed so far.
type PurchaseEdit =
    { PurchaseId: string
      NameDraft: string
      PriceDraft: string }

/// Registers the service worker (pwa.js). `onNeedRefresh` is called when a
/// new version has installed and is waiting, with the function that
/// switches to it and reloads.
[<Import("register", "./pwa.js")>]
let private registerPwa (onNeedRefresh: (unit -> unit) -> unit) : unit = jsNative

/// iOS keeps a native undo stack of everything typed into the page, and a
/// shake offers to undo it ("Undo Typing?") - long after the field was
/// committed and blanked, and even from being carried round a shop. No web
/// API clears that stack, but WebKit clears the whole page's whenever any
/// frame closes its document (FrameLoader::closeURL ->
/// Editor::clearUndoRedoOperations -> WebPageProxy::clearAllEditCommands ->
/// NSUndoManager removeAllActions), and detaching an iframe does just that.
/// So: a throwaway iframe. Harmless elsewhere; run once typing is committed.
let private forgetTyping =
    Cmd.ofEffect (fun _ ->
        let frame = document.createElement "iframe"
        frame.setAttribute ("hidden", "")
        frame.setAttribute ("aria-hidden", "true")
        document.body.appendChild frame |> ignore
        frame.remove ())

/// An ingredient's aisle being looked up from its recipe: still out, or what
/// came of it.
type AisleLookup =
    | Looking
    | Looked of Shared.AisleAnswer

/// Looking for a home Walmart on the settings page: what is typed, and what it
/// found - `None` until it has been asked, and while it is being.
type StoreSearch =
    { Typed: string
      Searching: bool
      Found: Shared.Store list option }

/// Who is signed in. Data only starts syncing once we know.
type Session =
    | Checking
    | SignedOut
    | SignedIn of Shared.User

/// Every row sync has brought down, across every pantry the user belongs to.
/// The model's own lists (`Recipes` and the rest) hold the current pantry's
/// share of these, which is what the pages show; switching pantries is
/// re-filtering them, not re-querying.
type Synced =
    { Recipes: Recipe list
      ShoppingLists: ShoppingList list
      ShoppingItems: ShoppingItem list
      PurchaseLists: PurchaseList list
      Purchases: Purchase list
      Aisles: AisleRow list
      /// Aisles set by hand, which win over those.
      AisleFixes: AisleFix list
      Menus: Menu list
      MenuRecipes: MenuRecipe list
      MenuSides: MenuSide list
      Tags: Tag list
      RecipeTags: RecipeTag list }

type Model =
    { Page: Page
      Session: Session
      /// Where to land after signing in: the page that hit the 401.
      ReturnTo: string list
      Recipes: Recipe list
      /// Newest first; the head is the list shown and added to.
      ShoppingLists: ShoppingList list
      /// Every list's items; `currentList` picks out the ones on screen.
      ShoppingItems: ShoppingItem list
      /// Newest first; the head is the list shown and added to.
      PurchaseLists: PurchaseList list
      /// Every list's links; `currentPurchaseList` picks out the ones on screen.
      Purchases: Purchase list
      /// Where each grocery is kept, at whichever stores have been the home one.
      Aisles: AisleRow list
      /// Aisles set by hand, which win over those.
      AisleFixes: AisleFix list
      /// Whether groceries are under their aisles, and which aisles are shut.
      AisleView: Db.AisleView
      /// An aisle being typed over: which row it is on, and the text so far.
      EditingAisle: (string * string) option
      /// Aisles asked for from a recipe since the app opened, by store and
      /// `Aisle.key`.
      AisleLookups: Map<string * string, AisleLookup>
      /// `Some` while a home Walmart is being picked.
      StoreSearch: StoreSearch option
      /// The blank "Paste a product link" row.
      NewPurchase: string
      EditingPurchase: PurchaseEdit option
      /// Purchase awaiting confirmation to be removed.
      PendingPurchaseRemove: string option
      /// Newest first; the head is the menu shown and added to.
      Menus: Menu list
      /// Every menu's entries; `currentMenu` picks out the ones on screen.
      MenuRecipes: MenuRecipe list
      /// Every entry's sides.
      MenuSides: MenuSide list
      /// Every tag the user has, in the order they were made.
      Tags: Tag list
      /// Which tags are on which recipes.
      RecipeTags: RecipeTag list
      /// The tag the recipe list is filtered by, if any.
      TagFilter: string option
      /// The order the recipe list is in, and whether it has been turned
      /// round from that order's natural way (see `RecipeSort`).
      RecipeSort: RecipeSort
      RecipeSortReversed: bool
      /// The blank "Add a tag" row on a recipe's Tags tab.
      NewTag: string
      /// The tag being renamed (after a long press), and its name as typed
      /// so far.
      EditingTag: (string * string) option
      /// Tag awaiting confirmation to be deleted for good.
      PendingTagDelete: string option
      /// The blank "Add a side" row under each menu entry, by entry id.
      NewSides: Map<string, string>
      /// `Some` while the "New Recipe" modal is open.
      NewRecipe: RecipeForm option
      /// Detail-page form; `None` until the recipe being viewed has loaded.
      Edit: RecipeForm option
      DetailTab: DetailTab
      /// Recipe awaiting delete confirmation on the list page.
      PendingDelete: string option
      /// Menu entry awaiting confirmation to be taken off the menu.
      PendingMenuRemove: string option
      /// Awaiting confirmation to archive.
      PendingArchive: Archivable option
      /// Recipe whose ingredients are all on the list already, awaiting
      /// confirmation to add them again.
      PendingShoppingAdd: string option
      /// The blank row at the end of the grocery list.
      NewItem: string
      /// The grocery row being edited in place (after a long press),
      /// and its text as typed so far.
      EditingItem: (string * string) option
      /// The row swiped left to show what is behind it: a grocery's "Group", or
      /// a purchase's "Open".
      SwipedItem: string option
      /// `Some` while rows are being picked to merge into one: the ones picked
      /// so far, the name the merged row will have, and the name it started
      /// from (the swiped row's), which a group must move away from.
      Grouping: Grouping option
      /// The pantry the pages are showing: what the lists above were filtered
      /// by, and what everything written goes into. `None` only before the
      /// first sync has brought one down.
      Pantry: string option
      /// Every pantry the user belongs to, oldest first, so their own - made
      /// for them at their first sync - is the head. A pantry they have only
      /// asked to join is here too, which is how the header can name it.
      Pantries: Db.Pantry list
      /// Who is in those pantries and who has asked to be: their own
      /// membership of each, and, for a pantry they own, everyone else's.
      Members: PantryMember list
      /// True once the membership query has reported, which is what makes an
      /// empty `Members` mean "in no pantry" rather than "not asked yet".
      MembershipsKnown: bool
      /// The pantry's name as typed on the settings page, `None` unless it is
      /// being edited (the Save button is for the owner only).
      PantryNameEdit: string option
      /// True while the settings page has the camera open on a QR code.
      Scanning: bool
      /// Member awaiting confirmation to be taken out of the pantry.
      PendingMemberRemove: string option
      /// Everything sync has, which the lists above are the current pantry's
      /// share of.
      Synced: Synced
      /// What sync is doing: the waiting screen tells a first sync still on
      /// its way from one that can't be made, and the Sync button watches
      /// `LastSyncedAt` to know when the tap it is wearing has landed.
      Sync: Db.SyncState
      /// When Sync was last tapped, in epoch milliseconds, for as long as that
      /// tap is still outstanding. `Some` is what spins the button; it is put
      /// down when a sync finishes after it, or when it has waited long enough
      /// that something is clearly wrong.
      SyncRequestedAt: SyncRequest option
      /// The mobile bottom-sheet menu, toggled by the logo button.
      MenuOpen: bool
      /// Set once a new version is installed and waiting; calling it reloads
      /// into it. Shown as a bar that stays until tapped.
      Update: (unit -> unit) option
      Toast: Toast option }

/// Grocery rows being picked to become one: "Parmesan", "parmesan
/// cheese" and "grated parmesan" from three recipes, made "Parmesan".
/// The orders the recipe list can be put in, each its natural way round
/// first: newest first (how it arrives), title A-Z, or quickest to cook
/// first. Tapping the one already picked turns it round.
and RecipeSort =
    | RecentlyAdded
    | ByName
    | ByCookTime

/// A tap on Sync still waiting to land: when it was made, and what the last
/// sync before it said, so a sync finishing after it can be told apart.
and SyncRequest = { At: float; Before: float option }

and Grouping =
    { Selected: string list
      Name: string
      StartedFrom: string }

type Msg =
    | SessionChecked of Shared.User option
    | SignIn
    | SignOut
    | UrlChanged of string list
    | RecipesChanged of Recipe list
    | ShoppingListsChanged of ShoppingList list
    | ShoppingItemsChanged of ShoppingItem list
    | PurchaseListsChanged of PurchaseList list
    | PurchasesChanged of Purchase list
    | AislesChanged of AisleRow list
    | AisleFixesChanged of AisleFix list
    /// `row` is the grocery's id, or the ingredient's name on a recipe.
    | StartEditAisle of row: string * aisle: string
    | EditAisleChanged of string
    | SaveEditAisle of item: string
    | CancelEditAisle
    | ToggleGroupByAisle
    /// Shuts or opens the aisle with these items in it.
    | FoldAisle of itemIds: string list * folded: bool
    /// Crosses an aisle's heading out and shuts it, or the reverse. The items
    /// are left as they are.
    | CrossAisle of itemIds: string list * crossed: bool
    /// Has the server look for these in the home store, each by itself.
    | LookUpAisles of Db.Pantry * items: string list
    | AisleLookedUp of store: string * item: string * Shared.AisleAnswer
    | StartStoreSearch
    | StoreSearchChanged of string
    | SearchStores
    /// `None` when they couldn't be asked for.
    | StoresFound of Shared.Store list option
    | CancelStoreSearch
    /// A blank one is having none.
    | PickStore of Shared.Store
    | NewPurchaseChanged of string
    | AddPurchase
    | SetPurchaseDone of id: string * isDone: bool
    | StartEditPurchase of id: string
    | EditPurchaseName of string
    | EditPurchasePrice of string
    | SaveEditPurchase
    | CancelEditPurchase
    /// Has the server open the link again.
    | RecheckPurchase of id: string
    | ConfirmPurchaseRemove of id: string
    | CancelPurchaseRemove
    | RemovePurchase of id: string
    | MenusChanged of Menu list
    | MenuRecipesChanged of MenuRecipe list
    | AddToMenu of recipeId: string
    | MenuSidesChanged of MenuSide list
    | NewSideChanged of entryId: string * text: string
    | AddSide of entryId: string
    | RemoveSide of id: string
    /// One grocery row can stand for several sides (see `sideGroups`).
    | SetSidesDone of ids: string list * isDone: bool
    | PrintMenu
    | ConfirmMenuRemove of id: string
    | CancelMenuRemove
    | RemoveFromMenu of id: string
    | TagsChanged of Tag list
    | RecipeTagsChanged of RecipeTag list
    | NewTagChanged of string
    /// Adds what is in the blank row: a new tag, or one that already exists.
    | AddTag of recipeId: string
    | ToggleTag of recipeId: string * tagId: string
    | StartEditTag of id: string
    | EditTagChanged of string
    | SaveEditTag
    | CancelEditTag
    | ConfirmTagDelete of id: string
    | CancelTagDelete
    | DeleteTag of id: string
    /// `None` shows every recipe again.
    | FilterByTag of tagId: string option
    | SortRecipes of RecipeSort
    | AddToShoppingList of recipeId: string
    /// Add even though every ingredient is already on the list.
    | AddToShoppingListAnyway of recipeId: string
    | CancelShoppingAdd
    | NewItemChanged of string
    | AddNewItem
    | SetShoppingItemDone of id: string * isDone: bool
    | StartEditItem of id: string
    | EditItemChanged of string
    | SaveEditItem
    | CancelEditItem
    /// `None` slides the swiped row back.
    | SwipeItem of id: string option
    /// From a swiped row's "Group": picks start with that row.
    | StartGrouping of id: string
    | ToggleGroupItem of id: string
    | GroupNameChanged of string
    | CancelGrouping
    | ConfirmGrouping
    /// Puts a group's items back on the list and takes the group away.
    | Ungroup of id: string
    | ConfirmArchive of Archivable
    | CancelArchive
    | Archive of Archivable
    | OpenNewRecipe
    | CloseNewRecipe
    | NewTitleChanged of string
    | NewBodyChanged of string
    | AddRecipe
    | EditTitleChanged of string
    | EditBodyChanged of string
    | SelectDetailTab of DetailTab
    | SaveRecipe of id: string
    | ConfirmDelete of id: string
    | CancelDelete
    | DeleteRecipe of id: string
    | SyncChanged of Db.SyncState
    /// Reconnects the sync stream by hand: the Sync button in the header, and
    /// "Try again" on the waiting screen.
    | Resync
    /// A tap on Sync that has waited long enough without landing.
    | SyncTimedOut of requestedAt: float
    | PantriesChanged of Db.Pantry list
    | PantryMembersChanged of PantryMember list
    | SelectPantry of id: string option
    | EditPantryName of string
    | SavePantryName
    | SharePantryCode
    | StartScan
    | StopScan
    | Scanned of text: string
    | ScanFailed of message: string
    | ApproveMember of id: string
    | ConfirmMemberRemove of id: string
    | CancelMemberRemove
    | RemoveMember of id: string
    | ToggleMenu
    | UpdateAvailable of reload: (unit -> unit)
    /// Starts the exit animation...
    | HideToast of seq: int
    /// ...and, once it has played, unmounts.
    | RemoveToast of seq: int
    | Ignore

let private parseUrl (segments: string list) =
    match segments with
    | [] -> RecipeList
    | [ "recipe"; id ] -> RecipeDetail id
    | [ "groceries" ] -> Groceries
    | [ "shopping-list" ] -> Purchases
    | [ "menu" ] -> Menu
    | [ "settings" ] -> Settings
    | [ "login" ] -> Login
    | [ "terms" ] -> Terms
    | [ "privacy" ] -> Privacy
    | _ -> NotFound

/// What the usage counters know each page as - the same names as
/// `Shared.Usage.sections`, which is what the server will accept. Every
/// recipe is `recipe`: a line per recipe would be a chart of the library, not
/// of how much the app is used. `NotFound` is nobody opening anything.
let private sectionOf page =
    match page with
    | RecipeList -> Some "recipes"
    | RecipeDetail _ -> Some "recipe"
    | Groceries -> Some "groceries"
    | Purchases -> Some "shopping-list"
    | Menu -> Some "menu"
    | Settings -> Some "settings"
    | Login -> Some "login"
    | Terms -> Some "terms"
    | Privacy -> Some "privacy"
    | NotFound -> None

let private countPage page =
    match sectionOf page with
    | Some section -> Cmd.ofEffect (fun _ -> Db.countPageview section)
    | None -> Cmd.none

let private after (ms: int) (msg: Msg) =
    Cmd.ofEffect (fun dispatch -> window.setTimeout ((fun () -> dispatch msg), ms) |> ignore)

/// How long a tap on Sync waits for a sync to finish before giving up on it.
/// Long enough for a phone waking up on a slow connection to get a stream
/// back, short enough that nobody is left watching it spin.
let private syncTimeoutMs = 10_000

/// How long the toast's enter/exit animations run (index.css).
let private toastAnimationMs = 150

/// Shows a toast for a couple of seconds - twice that when there is an Undo
/// on it, since a tap target has to be reached before it goes.
let private toastWith (undo: CheckedOff option) (text: string) (model: Model) =
    let seq = (model.Toast |> Option.map (fun t -> t.Seq) |> Option.defaultValue 0) + 1

    { model with Toast = Some { Seq = seq; Text = text; Leaving = false; Undo = undo } },
    after (if undo.IsSome then 4000 else 2000) (HideToast seq)

/// Shows `text` for a couple of seconds.
let private toast (text: string) (model: Model) = toastWith None text model

/// The toast a checked-off item raises: nothing but "Undo".
let private undoToast (what: CheckedOff) (model: Model) = toastWith (Some what) "" model

/// Starts the toast's exit, if there is one; otherwise nothing to do.
let private dismissToast (model: Model) =
    match model.Toast with
    | Some t when not t.Leaving -> { model with Toast = Some { t with Leaving = true } }, after toastAnimationMs (RemoveToast t.Seq)
    | _ -> model, Cmd.none

/// Saves something being checked off or un-checked, with the toast to match:
/// an Undo when it is checked off, and when it is un-checked - by the Undo
/// itself, or by tapping the row again - the end of that toast, which is left
/// with nothing to offer.
let private withUndo (what: CheckedOff) (isDone: bool) (save: Cmd<Msg>) (model: Model) =
    let model, toastCmd =
        match model.Toast with
        | _ when isDone -> undoToast what model
        | Some t when t.Undo = Some what -> dismissToast model
        | _ -> model, Cmd.none

    model, Cmd.batch [ save; toastCmd ]

let private fireAndForget (work: JS.Promise<'a>) =
    Cmd.OfPromise.either (fun () -> work) () (fun _ -> Ignore) (fun err ->
        Browser.Dom.console.error err
        Ignore)

/// Once signed in: open the live queries and start syncing.
let private startSync () =
    Cmd.batch
        [ Cmd.ofEffect (fun dispatch -> Db.watchSync (SyncChanged >> dispatch))
          Cmd.ofEffect (fun _ -> Db.keepSynced ())
          Cmd.ofEffect (fun dispatch -> Db.watchPantries (PantriesChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchPantryMembers (PantryMembersChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchRecipes (RecipesChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchShoppingLists (ShoppingListsChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchShoppingItems (ShoppingItemsChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchPurchaseLists (PurchaseListsChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchPurchases (PurchasesChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchAisles (AislesChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchAisleFixes (AisleFixesChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchMenus (MenusChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchMenuRecipes (MenuRecipesChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchMenuSides (MenuSidesChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchTags (TagsChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> Db.watchRecipeTags (RecipeTagsChanged >> dispatch))
          Cmd.ofEffect (fun _ -> Db.connect () |> Promise.catch (fun e -> console.error e) |> ignore) ]

/// Opens on whoever was signed in last time, straight out of localStorage,
/// rather than on a spinner while /me is asked about it. The app runs on local
/// data, which is already on the device, so the only thing a round trip to the
/// server was buying was the wait: there is a screen to draw and everything
/// needed to draw it. `SessionChecked` then confirms it, or takes it away and
/// sends the browser to /login, which is what an expired session looked like
/// anyway.
///
/// Only a browser that has never signed in here - nothing remembered, no local
/// data either - still starts at `Checking`, where a spinner is the honest
/// answer.
let init () =
    let remembered = Db.rememberedUser ()

    let page =
        match remembered, parseUrl (Router.currentUrl ()) with
        // Already signed in has no business on /login.
        | Some _, Login ->
            Router.replace []
            RecipeList
        | _, page -> page

    { Page = page
      Session =
        match remembered with
        | Some user -> SignedIn user
        | None -> Checking
      ReturnTo = []
      Recipes = []
      ShoppingLists = []
      ShoppingItems = []
      PurchaseLists = []
      Purchases = []
      Aisles = []
      AisleFixes = []
      EditingAisle = None
      AisleView = Db.AisleView.load ()
      AisleLookups = Map.empty
      StoreSearch = None
      NewPurchase = ""
      EditingPurchase = None
      PendingPurchaseRemove = None
      Menus = []
      MenuRecipes = []
      MenuSides = []
      NewSides = Map.empty
      Tags = []
      RecipeTags = []
      TagFilter = None
      RecipeSort = RecentlyAdded
      RecipeSortReversed = false
      NewTag = ""
      EditingTag = None
      PendingTagDelete = None
      NewRecipe = None
      Edit = None
      DetailTab = RecipeTab
      PendingDelete = None
      PendingMenuRemove = None
      PendingArchive = None
      PendingShoppingAdd = None
      EditingItem = None
      SwipedItem = None
      Grouping = None
      NewItem = ""
      // Which pantry this browser was last left on. Whether it is still one
      // to show is settled once the pantries themselves arrive.
      Pantry = Db.PickedPantry.get ()
      Pantries = []
      Members = []
      MembershipsKnown = false
      PantryNameEdit = None
      Scanning = false
      PendingMemberRemove = None
      Synced =
        { Recipes = []
          ShoppingLists = []
          ShoppingItems = []
          PurchaseLists = []
          Purchases = []
          Aisles = []
          AisleFixes = []
          Menus = []
          MenuRecipes = []
          MenuSides = []
          Tags = []
          RecipeTags = [] }
      Sync = Db.noSync
      SyncRequestedAt = None
      MenuOpen = false
      Update = None
      Toast = None },
    Cmd.batch
        [ Cmd.ofEffect (fun dispatch -> Router.onUrlChanged (UrlChanged >> dispatch))
          Cmd.ofEffect (fun dispatch -> registerPwa (UpdateAvailable >> dispatch))
          // Opening on a remembered user is opening on a page, so that page is
          // counted here; the `Checking` route counts its first page once the
          // session settles, which is when it learns which page that is.
          if remembered.IsSome then
              startSync ()
              countPage page
          Cmd.OfPromise.either Db.currentUser () SessionChecked (fun err ->
              console.error err
              SessionChecked None) ]

// ---------------------------------------------------------------------------
// Pantries
// ---------------------------------------------------------------------------

let private userId (model: Model) =
    match model.Session with
    | SignedIn user -> user.Id
    | _ -> ""

/// One pantry's share of a list of rows. Nothing at all until there is a
/// pantry to show: every row belongs to one, so an empty list is the honest
/// answer while the first sync is still on its way.
let private inPantry (pantry: string option) (pantryOf: 'row -> string) (rows: 'row list) =
    match pantry with
    | None -> []
    | Some id -> rows |> List.filter (fun row -> pantryOf row = id)

/// This user's own membership of each pantry they belong to.
let private myMemberships (model: Model) =
    let me = userId model
    model.Members |> List.filter (fun m -> m.user_id = me)

/// Whether they have been let into a pantry, which is what makes its rows
/// theirs to see and change.
let private isApproved (model: Model) (pantryId: string) =
    myMemberships model
    |> List.exists (fun m -> m.pantry_id = pantryId && m.status = Shared.Pantry.Approved)

/// The pantry to show: the one picked, while it is still one they are approved
/// in, and failing that their own - joining a household whose pantry is older
/// than yours is no reason for the app to open in it. One they have only asked
/// to join is no candidate at all; none of its rows are here to show.
let private pantryToShow (model: Model) =
    match model.Pantry with
    | Some id when isApproved model id -> Some id
    | _ ->
        let me = userId model

        model.Pantries
        |> List.filter (fun p -> isApproved model p.id)
        // A stable sort, so within each group they stay oldest first.
        |> List.sortBy (fun p -> p.user_id <> me)
        |> List.tryHead
        |> Option.map (fun p -> p.id)

/// One pantry's rows, keeping anything on screen that the queries haven't
/// caught up with. A write is shown before its query confirms it (`Recipes =
/// recipe :: model.Recipes` and friends), and that row is in `shown` but not
/// yet in `synced`; dropping it would blink it off the page. A row of the
/// pantry being left, on the other hand, is not kept - it isn't the pantry's.
let private refilled (idOf: 'row -> string) (pantryOf: 'row -> string) pantry (shown: 'row list) (synced: 'row list) =
    let confirmed = inPantry pantry pantryOf synced
    let known = confirmed |> List.map idOf |> Set.ofList

    confirmed
    @ (inPantry pantry pantryOf shown |> List.filter (fun row -> not (known.Contains(idOf row))))

/// Settles which pantry is current and refills every list from what has
/// synced. Everything that can change the answer - memberships arriving, the
/// header switching - ends here, and the pantry landed on is remembered for
/// the next time this browser opens.
///
/// Moving to another pantry also drops what belonged to the one being left:
/// half-typed rows, the tag filter, the recipe being edited. That happens on a
/// switch in the header and, just as much, when an approval is taken away and
/// the app falls back to another pantry under the user's feet. Arriving at the
/// first pantry of all (`None` until then) leaves everything be: a page opened
/// straight from a link is waiting for exactly that.
let private refresh (model: Model) =
    // The memberships are what decide which pantry to show, and the pantries
    // query can land before them. Answering `None` in that gap would throw an
    // app that has its data already back to the waiting screen, so until the
    // memberships have reported the pantry this browser was left on stands.
    let pantry = if model.MembershipsKnown then pantryToShow model else model.Pantry
    let synced = model.Synced

    match pantry with
    | Some id when Some id <> Db.PickedPantry.get () -> Db.PickedPantry.set id
    | _ -> ()

    let moved = model.Pantry.IsSome && pantry <> model.Pantry

    let model =
        if not moved then
            model
        else
            // A recipe belongs to the pantry it was opened from, so its page
            // has nothing left to show.
            let page =
                match model.Page with
                | RecipeDetail _ ->
                    Router.navigate []
                    RecipeList
                | page -> page

            { model with
                Page = page
                Edit = None
                TagFilter = None
                NewItem = ""
                NewPurchase = ""
                EditingPurchase = None
                PendingPurchaseRemove = None
                StoreSearch = None
                NewTag = ""
                NewSides = Map.empty
                EditingItem = None
                EditingTag = None
                PantryNameEdit = None
                PendingMemberRemove = None }

    { model with
        Pantry = pantry
        Recipes = refilled (fun (r: Recipe) -> r.id) (fun r -> r.pantry_id) pantry model.Recipes synced.Recipes
        ShoppingLists =
            refilled (fun (l: ShoppingList) -> l.id) (fun l -> l.pantry_id) pantry model.ShoppingLists synced.ShoppingLists
        ShoppingItems =
            refilled (fun (i: ShoppingItem) -> i.id) (fun i -> i.pantry_id) pantry model.ShoppingItems synced.ShoppingItems
        PurchaseLists =
            refilled (fun (l: PurchaseList) -> l.id) (fun l -> l.pantry_id) pantry model.PurchaseLists synced.PurchaseLists
        Purchases = refilled (fun (p: Purchase) -> p.id) (fun p -> p.pantry_id) pantry model.Purchases synced.Purchases
        Aisles = inPantry pantry (fun (a: AisleRow) -> a.pantry_id) synced.Aisles
        AisleFixes = inPantry pantry (fun (a: AisleFix) -> a.pantry_id) synced.AisleFixes
        Menus = refilled (fun (m: Menu) -> m.id) (fun m -> m.pantry_id) pantry model.Menus synced.Menus
        MenuRecipes =
            refilled (fun (e: MenuRecipe) -> e.id) (fun e -> e.pantry_id) pantry model.MenuRecipes synced.MenuRecipes
        MenuSides = refilled (fun (s: MenuSide) -> s.id) (fun s -> s.pantry_id) pantry model.MenuSides synced.MenuSides
        Tags = refilled (fun (t: Tag) -> t.id) (fun t -> t.pantry_id) pantry model.Tags synced.Tags
        RecipeTags = refilled (fun (l: RecipeTag) -> l.id) (fun l -> l.pantry_id) pantry model.RecipeTags synced.RecipeTags }

/// One line of the header dropdown. A membership asked for but not yet
/// approved is here too - that is the point of it, so the wait is visible -
/// named by its pantry once that has synced, and by its id until then.
type private PantryChoice = { Id: string; Name: string; Approved: bool }

let private pantryChoices (model: Model) =
    myMemberships model
    |> List.map (fun m ->
        { Id = m.pantry_id
          Name =
            model.Pantries
            |> List.tryFind (fun p -> p.id = m.pantry_id)
            |> Option.map (fun p -> p.name)
            |> Option.defaultValue "Pantry"
          Approved = m.status = Shared.Pantry.Approved })

/// The pantry being shown, as its row, once that has synced.
let private currentPantry (model: Model) =
    model.Pantry
    |> Option.bind (fun id -> model.Pantries |> List.tryFind (fun p -> p.id = id))

/// Whether the user owns the pantry being shown. Renaming it, letting people
/// in and putting them out are the owner's alone; everything else in a pantry
/// is any member's.
let private ownsCurrent (model: Model) =
    match currentPantry model with
    | Some pantry -> pantry.user_id = userId model
    | None -> false

/// Everyone in the current pantry: its owner first, then in the order they
/// asked to join.
let private currentMembers (model: Model) =
    match currentPantry model with
    | None -> []
    | Some pantry ->
        model.Members
        |> List.filter (fun m -> m.pantry_id = pantry.id)
        |> List.sortBy (fun m -> (m.user_id <> pantry.user_id), m.created_at, m.id)

/// Who made a row, named the way the settings page names them - so a member
/// whose own client has synced their name reads as "Joe", and one whose
/// hasn't as their email or the short form of their id.
///
/// `None` when there is nobody to name: a row from before rows remembered
/// who made them (`user_id` is ''), or one made by someone who has since
/// been put out of the pantry, whose member row went with them.
let private whoAdded (model: Model) (rowUserId: string) =
    if rowUserId = "" then
        None
    else
        model.Members
        |> List.tryFind (fun m -> m.user_id = rowUserId && Some m.pantry_id = model.Pantry)
        |> Option.map (fun m -> Shared.Pantry.memberName m.name m.email m.user_id)

/// That name as the note beside a row: "(Added by Joe)", and nothing at all
/// when there is nobody to name. The groceries and the menu each build
/// their own, folding what else they have to say into the same parenthesis.
let private addedByNote (model: Model) (rowUserId: string) =
    Shared.Note.text [ Shared.Note.addedBy (whoAdded model rowUserId) ]

let private findRecipe id (recipes: Recipe list) =
    recipes |> List.tryFind (fun r -> r.id = id)

let private formOf (recipe: Recipe) = { Title = recipe.title; Body = recipe.body }

let private currentList (model: Model) = List.tryHead model.ShoppingLists

let private currentPurchaseList (model: Model) = List.tryHead model.PurchaseLists

let private findPurchase (id: string) (model: Model) =
    model.Purchases |> List.tryFind (fun p -> p.id = id)

/// The purchases with one of them changed, in the order the query has them.
let private withPurchase (id: string) (change: Purchase -> Purchase) (model: Model) =
    { model with
        Purchases =
            model.Purchases
            |> List.map (fun p -> if p.id = id then change p else p)
            |> List.sortBy (fun p -> p.``done``, p.created_at, p.id) }

/// A group needs something picked and a name of its own: the name it started
/// from is one of the rows being merged, so keeping it would be no grouping.
let private canGroup (g: Grouping) =
    let name = g.Name.Trim()

    not g.Selected.IsEmpty
    && name <> ""
    && name.ToLowerInvariant() <> g.StartedFrom.Trim().ToLowerInvariant()

let private currentMenu (model: Model) = List.tryHead model.Menus

/// The current menu's entries with their recipes, in menu order. An entry
/// whose recipe hasn't synced yet (or was deleted elsewhere) is left out.
let private currentMenuEntries (model: Model) =
    match currentMenu model with
    | None -> []
    | Some menu ->
        model.MenuRecipes
        |> List.filter (fun e -> e.menu_id = menu.id)
        |> List.choose (fun e -> findRecipe e.recipe_id model.Recipes |> Option.map (fun r -> e, r))

/// Sides of the current menu, grouped under their entries in menu order.
let private currentMenuSides (model: Model) =
    match currentMenu model with
    | None -> []
    | Some menu ->
        model.MenuRecipes
        |> List.filter (fun e -> e.menu_id = menu.id)
        |> List.collect (fun e -> model.MenuSides |> List.filter (fun s -> s.menu_recipe_id = e.id))

/// One row per distinct side name for the groceries: sides on the menu
/// have to be "green beans" and "green beans" (exact text) to count as one
/// thing, since only the same spelling is surely the same dish. Each group
/// keeps the order of its first appearance, and is done when every side in
/// it is.
type private SideGroup = { Name: string; Ids: string list; Done: bool }

let private sideGroups (sides: MenuSide list) =
    sides
    |> List.groupBy (fun s -> s.name)
    |> List.map (fun (name, group) ->
        { Name = name
          Ids = group |> List.map (fun s -> s.id)
          Done = group |> List.forall (fun s -> s.``done`` <> 0) })

/// A recipe's tags, in the order they are shown.
let private tagsOf (model: Model) (recipeId: string) =
    let ids =
        model.RecipeTags
        |> List.filter (fun l -> l.recipe_id = recipeId)
        |> List.map (fun l -> l.tag_id)
        |> Set.ofList

    model.Tags |> List.filter (fun t -> ids.Contains t.id) |> Shared.Tag.sorted (fun t -> t.name)

/// The tag the recipe list is filtered by, once it is known to still exist:
/// a tag deleted on another device leaves the filter pointing at nothing,
/// and that should show every recipe, not none.
let private activeTag (model: Model) =
    model.TagFilter |> Option.filter (fun id -> model.Tags |> List.exists (fun t -> t.id = id))

/// The recipes the list page shows: all of them, or the ones carrying the
/// tag being filtered by, in the order picked above the list. A recipe that
/// says nothing about how long it takes goes after every one that does.
let private shownRecipes (model: Model) =
    let recipes =
        match activeTag model with
        | None -> model.Recipes
        | Some tagId ->
            let tagged =
                model.RecipeTags
                |> List.filter (fun l -> l.tag_id = tagId)
                |> List.map (fun l -> l.recipe_id)
                |> Set.ofList

            model.Recipes |> List.filter (fun r -> tagged.Contains r.id)

    let turn list =
        if model.RecipeSortReversed then List.rev list else list

    match model.RecipeSort with
    // Newest first is the order the query already hands them over in.
    | RecentlyAdded -> turn recipes
    | ByName -> recipes |> List.sortBy (fun r -> r.title.Trim().ToLowerInvariant()) |> turn
    | ByCookTime ->
        // Turned round, the slowest come first, but the ones with no time
        // stay at the end either way: they have nothing to be sorted by.
        let timed, untimed =
            recipes
            |> List.map (fun r -> r, Cooklang.totalMinutes (Cooklang.parse r.body).Recipe)
            |> List.partition (fun (_, minutes) -> minutes.IsSome)

        (timed |> List.sortBy (fun (r, minutes) -> minutes, r.title.ToLowerInvariant()) |> List.map fst |> turn)
        @ (untimed |> List.map fst |> List.sortBy (fun r -> r.title.ToLowerInvariant()))

type private Quantity = Cooklang.Quantity

let private ingredientsOf (recipe: Recipe) =
    Cooklang.ingredients (Cooklang.parse recipe.body).Recipe

/// Where the current pantry's home store keeps things, by `Aisle.key`: "" for
/// what was looked up and has no aisle. Empty without a home store.
let private homeAisles (model: Model) =
    match currentPantry model with
    | Some pantry when pantry.walmart_store <> "" ->
        let synced =
            model.Aisles
            |> List.filter (fun a -> a.store_id = pantry.walmart_store)
            |> List.map (fun a -> a.item, a.aisle)
            |> Map.ofList

        // One just found here needn't wait to sync down.
        let found =
            (synced, model.AisleLookups)
            ||> Map.fold (fun all (store, item) lookup ->
                match lookup with
                | Looked { Aisle = aisle } when aisle <> "" && store = pantry.walmart_store -> Map.add item aisle all
                | _ -> all)

        // Last, so that nothing looked up ever covers one set by hand.
        model.AisleFixes
        |> List.filter (fun f -> f.store_id = pantry.walmart_store)
        |> List.fold (fun all f -> Map.add f.item f.aisle all) found
    | _ -> Map.empty

let private mark (ids: string list) (on: bool) (set: Set<string>) =
    if on then Set.union set (Set.ofList ids) else Set.difference set (Set.ofList ids)

/// Lays the grocery list out so, and keeps it on this device - without the
/// items that have gone since.
let private setAisleView (view: Db.AisleView) (model: Model) =
    let here = model.ShoppingItems |> List.map (fun i -> i.id) |> Set.ofList

    let view =
        { view with
            Folded = Set.intersect view.Folded here
            Crossed = Set.intersect view.Crossed here }

    { model with AisleView = view }, Cmd.ofEffect (fun _ -> Db.AisleView.save view)

/// Puts a recipe's ingredients on the list, shown at once and persisted
/// after. The recipe is in the current pantry, so the list is too.
let private addToShoppingList (recipe: Recipe) (model: Model) =
    let lists, items, plan =
        Db.planShoppingAdd recipe.pantry_id (userId model) model.ShoppingLists model.ShoppingItems (ingredientsOf recipe)

    { model with
        ShoppingLists = lists
        ShoppingItems = items
        PendingShoppingAdd = None },
    fireAndForget (Db.addToShoppingList plan)

/// `addToShoppingList`, then a toast naming the list it went on.
let private addToShoppingListWithToast (recipe: Recipe) (model: Model) =
    if (ingredientsOf recipe).IsEmpty then
        toast $"\"{recipe.title}\" has no ingredients to add" model
    else
        let model, cmd = addToShoppingList recipe model
        let model, showToast = toast $"\"{recipe.title}\" added to {(List.head model.ShoppingLists).name}" model
        model, Cmd.batch [ cmd; showToast ]

let private updateModel msg model =
    match msg with
    | SessionChecked(Some user) ->
        // A signed-in user has no business on /login.
        let page =
            if model.Page = Login then
                Router.replace []
                RecipeList
            else
                model.Page

        // The app that opened on a remembered user has been syncing since
        // `init`; this only confirms who that user is.
        let cmd =
            match model.Session with
            | SignedIn _ -> Cmd.none
            | Checking
            | SignedOut -> startSync ()

        { model with Session = SignedIn user; Page = page }, cmd
    | SessionChecked None ->
        let returnTo = if isPublic model.Page then [] else Router.currentUrl ()
        if not (isPublic model.Page) then Router.replace [ "login" ]

        let page = if isPublic model.Page then model.Page else Login

        // The remembered user the app opened on is signed out after all, so
        // the stream started for them has to go: its credentials call is a 401
        // and PowerSync would keep asking, once a second, behind the login
        // page. The local data stays - this browser may well sign the same
        // person back in.
        let cmd =
            match model.Session with
            | SignedIn _ -> fireAndForget (Db.stopSync ())
            | Checking
            | SignedOut -> Cmd.none

        { model with Session = SignedOut; Page = page; ReturnTo = returnTo }, cmd
    // Off the login page before the browser leaves for Keycloak: what is on
    // screen at that moment is what stays there until the app loads again.
    | SignIn -> { model with Session = Checking }, Cmd.ofEffect (fun _ -> Db.signIn (Router.format model.ReturnTo))
    | SignOut -> model, fireAndForget (Db.signOut ())
    | UrlChanged segments ->
        let page = parseUrl segments

        let edit =
            match page with
            | RecipeDetail id -> findRecipe id model.Recipes |> Option.map formOf
            | _ -> None

        // Moving to another screen is the moment to find out what has changed
        // elsewhere: it is a fresh thing being looked at, and it is the one
        // instant the wait for a stream to come back costs nothing. Someone
        // who tapped Menu to see tonight's menu should not have to leave and
        // come back for the version the rest of the pantry is looking at.
        // `syncNow` drops a repeat within its quiet window, so flicking
        // between tabs is one reconnect, not one per tab.
        let synced =
            match model.Session with
            | SignedIn _ -> Cmd.ofEffect (fun _ -> Db.syncNow ())
            | Checking
            | SignedOut -> Cmd.none

        { model with
            Page = page
            Edit = edit
            DetailTab = RecipeTab
            NewTag = ""
            EditingTag = None
            PantryNameEdit = None
            Scanning = false
            PendingMemberRemove = None
            SwipedItem = None
            Grouping = None
            EditingPurchase = None
            PendingPurchaseRemove = None
            StoreSearch = None
            EditingAisle = None
            MenuOpen = false },
        synced
    // Each query holds every pantry's rows; the model keeps those and shows
    // the current pantry's. Only the list that changed is refilled, so a write
    // already on screen isn't wiped by another query landing before its own.
    | RecipesChanged recipes ->
        let shown = inPantry model.Pantry (fun (r: Recipe) -> r.pantry_id) recipes

        // Populate the detail form once the recipe arrives; never clobber an in-progress edit.
        let edit =
            match model.Page, model.Edit with
            | RecipeDetail id, None -> findRecipe id shown |> Option.map formOf
            | _ -> model.Edit

        { model with
            Synced = { model.Synced with Recipes = recipes }
            Recipes = shown
            Edit = edit },
        Cmd.none
    | ShoppingListsChanged lists ->
        { model with
            Synced = { model.Synced with ShoppingLists = lists }
            ShoppingLists = inPantry model.Pantry (fun (l: ShoppingList) -> l.pantry_id) lists },
        Cmd.none
    | ShoppingItemsChanged items ->
        { model with
            Synced = { model.Synced with ShoppingItems = items }
            ShoppingItems = inPantry model.Pantry (fun (i: ShoppingItem) -> i.pantry_id) items },
        Cmd.none
    | PurchaseListsChanged lists ->
        { model with
            Synced = { model.Synced with PurchaseLists = lists }
            PurchaseLists = inPantry model.Pantry (fun (l: PurchaseList) -> l.pantry_id) lists },
        Cmd.none
    | PurchasesChanged purchases ->
        { model with
            Synced = { model.Synced with Purchases = purchases }
            Purchases = inPantry model.Pantry (fun (p: Purchase) -> p.pantry_id) purchases },
        Cmd.none
    | AislesChanged aisles ->
        { model with
            Synced = { model.Synced with Aisles = aisles }
            Aisles = inPantry model.Pantry (fun (a: AisleRow) -> a.pantry_id) aisles },
        Cmd.none
    | AisleFixesChanged fixes ->
        { model with
            Synced = { model.Synced with AisleFixes = fixes }
            AisleFixes = inPantry model.Pantry (fun (a: AisleFix) -> a.pantry_id) fixes },
        Cmd.none
    | StartEditAisle(row, aisle) -> { model with EditingAisle = Some(row, aisle); SwipedItem = None }, Cmd.none
    | EditAisleChanged text ->
        { model with EditingAisle = model.EditingAisle |> Option.map (fun (row, _) -> row, text) }, Cmd.none
    | CancelEditAisle -> { model with EditingAisle = None }, Cmd.none
    | SaveEditAisle item ->
        match model.EditingAisle, currentPantry model with
        | Some(_, typed), Some pantry ->
            let item = Shared.Aisle.key item
            let aisle = Shared.Aisle.clean typed
            let model = { model with EditingAisle = None }
            let isIt (f: AisleFix) = f.store_id = pantry.walmart_store && f.item = item

            // Left as it was, or empty all along: not a correction.
            if aisle = (homeAisles model |> Map.tryFind item |> Option.defaultValue "") then
                model, Cmd.none
            else
                let fix =
                    { AisleFix.id = string (Guid.NewGuid())
                      pantry_id = pantry.id
                      store_id = pantry.walmart_store
                      item = item
                      aisle = aisle }

                { model with
                    AisleFixes = List.filter (isIt >> not) model.AisleFixes @ (if aisle = "" then [] else [ fix ]) },
                fireAndForget (Db.setAisle fix (userId model))
        | _ -> { model with EditingAisle = None }, Cmd.none
    | MenusChanged menus ->
        { model with
            Synced = { model.Synced with Menus = menus }
            Menus = inPantry model.Pantry (fun (m: Menu) -> m.pantry_id) menus },
        Cmd.none
    | MenuRecipesChanged entries ->
        { model with
            Synced = { model.Synced with MenuRecipes = entries }
            MenuRecipes = inPantry model.Pantry (fun (e: MenuRecipe) -> e.pantry_id) entries },
        Cmd.none
    | MenuSidesChanged sides ->
        { model with
            Synced = { model.Synced with MenuSides = sides }
            MenuSides = inPantry model.Pantry (fun (s: MenuSide) -> s.pantry_id) sides },
        Cmd.none
    | TagsChanged tags ->
        { model with
            Synced = { model.Synced with Tags = tags }
            Tags = inPantry model.Pantry (fun (t: Tag) -> t.pantry_id) tags },
        Cmd.none
    | RecipeTagsChanged links ->
        { model with
            Synced = { model.Synced with RecipeTags = links }
            RecipeTags = inPantry model.Pantry (fun (l: RecipeTag) -> l.pantry_id) links },
        Cmd.none
    | SyncChanged sync ->
        let model = { model with Sync = sync }

        // A tap on Sync is answered by the next sync to finish after it, which
        // is the one it asked for. "Nothing new" is a real answer and lands
        // here the same way, since `LastSyncedAt` moves on an empty checkpoint
        // too - so the button always stops, and always says something.
        //
        // "After it" is not simply `syncedAt >= At`: PowerSync keeps that
        // time to the whole second, so a sync that lands in the same second
        // as the tap reads as having finished before it - the new recipes
        // arrive and the button times out anyway. A time that has moved on
        // from the one before the tap is a sync since, whatever it says; one
        // within the second of the tap counts too.
        match model.SyncRequestedAt, sync.LastSyncedAt with
        | Some request, Some syncedAt when request.Before <> Some syncedAt || syncedAt >= request.At - 1000.0 ->
            toast "Up to date" { model with SyncRequestedAt = None }
        | _ -> model, Cmd.none
    // The button and "Try again" both mean "now", so this is `resync` rather
    // than `syncNow`: a quiet window that silently dropped the tap would be
    // the very thing the button exists to fix.
    | Resync ->
        let requestedAt = JS.Constructors.Date.now ()

        { model with SyncRequestedAt = Some { At = requestedAt; Before = model.Sync.LastSyncedAt } },
        Cmd.batch
            [ fireAndForget (Db.resync ())
              // Nothing comes back from a sync that cannot be made, so the
              // button would spin until the app was closed. This is what puts
              // it down and says so.
              after syncTimeoutMs (SyncTimedOut requestedAt) ]
    | SyncTimedOut requestedAt ->
        // Only the tap this timer was set for; a later one has its own.
        match model.SyncRequestedAt with
        | Some request when request.At = requestedAt ->
            // Either way the server hears what this tap saw, so a button that
            // keeps getting it wrong can be read about rather than guessed at.
            let report outcome =
                Cmd.ofEffect (fun _ ->
                    Db.reportSync
                        $"{outcome} tap={request.At} before={request.Before} now={model.Sync.LastSyncedAt} ua={(string window?navigator?userAgent)}\n{Db.syncLog ()}")

            // A stream that is up and quiet with no error has done what a sync
            // does, even if PowerSync never moved its clock to say so.
            if model.Sync.Settled then
                let model, showToast = toast "Up to date" { model with SyncRequestedAt = None }
                model, Cmd.batch [ showToast; report "settled-without-checkpoint" ]
            else
                let model, showToast = toast "Couldn't sync. Check your connection." { model with SyncRequestedAt = None }
                model, Cmd.batch [ showToast; report "timed-out" ]
        | _ -> model, Cmd.none
    // Which pantries there are, and who is in them, can change which pantry is
    // current - an approval coming through, a membership taken away - so both
    // settle everything.
    | PantriesChanged pantries -> refresh { model with Pantries = pantries }, Cmd.none
    | PantryMembersChanged members ->
        refresh
            { model with
                Members = members
                MembershipsKnown = true },
        Cmd.none
    | NewTagChanged text -> { model with NewTag = text }, Cmd.none
    | AddTag recipeId ->
        match model.Pantry with
        | None -> model, forgetTyping
        | Some pantry ->
            let tags, links, plan = Db.planTagAdd pantry model.Tags model.RecipeTags recipeId model.NewTag

            { model with Tags = tags; RecipeTags = links; NewTag = "" },
            Cmd.batch [ fireAndForget (Db.addTag plan); forgetTyping ]
    | ToggleTag(recipeId, tagId) ->
        match model.RecipeTags |> List.tryFind (fun l -> l.recipe_id = recipeId && l.tag_id = tagId) with
        | Some link ->
            { model with RecipeTags = model.RecipeTags |> List.filter (fun l -> l.id <> link.id) },
            fireAndForget (Db.removeRecipeTag link.id)
        | None ->
            match model.Pantry with
            | None -> model, Cmd.none
            | Some pantry ->
                let link = Db.newRecipeTag pantry recipeId tagId
                { model with RecipeTags = model.RecipeTags @ [ link ] }, fireAndForget (Db.addRecipeTag link)
    | StartEditTag id ->
        match model.Tags |> List.tryFind (fun t -> t.id = id) with
        | Some tag -> { model with EditingTag = Some(id, tag.name) }, Cmd.none
        | None -> model, Cmd.none
    | EditTagChanged text ->
        match model.EditingTag with
        | Some(id, _) -> { model with EditingTag = Some(id, text) }, Cmd.none
        | None -> model, Cmd.none
    // A blank rename is a cancel, as on the grocery list; deleting is the ×.
    | SaveEditTag ->
        match model.EditingTag with
        | Some(id, text) when Shared.Tag.clean text <> "" ->
            let name = Shared.Tag.clean text
            let model = { model with EditingTag = None }

            match model.Tags |> List.tryFind (fun t -> t.id = id) with
            | Some tag when tag.name <> name ->
                match Shared.Tag.find (fun (t: Tag) -> t.name) name model.Tags with
                // Another tag goes by that name already, and two of the same
                // would be one tag as far as the rest of the app is concerned.
                | Some other when other.id <> id ->
                    let model, showToast = toast $"There is already a tag called \"{other.name}\"" model
                    model, Cmd.batch [ showToast; forgetTyping ]
                | _ ->
                    { model with Tags = model.Tags |> List.map (fun t -> if t.id = id then { t with name = name } else t) },
                    Cmd.batch [ fireAndForget (Db.renameTag id name); forgetTyping ]
            | _ -> model, forgetTyping
        | Some _ -> { model with EditingTag = None }, forgetTyping
        | None -> model, Cmd.none
    | CancelEditTag -> { model with EditingTag = None }, forgetTyping
    | ConfirmTagDelete id -> { model with PendingTagDelete = Some id }, Cmd.none
    | CancelTagDelete -> { model with PendingTagDelete = None }, Cmd.none
    | DeleteTag id ->
        { model with
            Tags = model.Tags |> List.filter (fun t -> t.id <> id)
            RecipeTags = model.RecipeTags |> List.filter (fun l -> l.tag_id <> id)
            TagFilter = (if model.TagFilter = Some id then None else model.TagFilter)
            EditingTag = None
            PendingTagDelete = None },
        fireAndForget (Db.deleteTag id)
    | FilterByTag tagId -> { model with TagFilter = tagId }, Cmd.none
    | SortRecipes sort ->
        if sort = model.RecipeSort then
            { model with RecipeSortReversed = not model.RecipeSortReversed }, Cmd.none
        else
            { model with RecipeSort = sort; RecipeSortReversed = false }, Cmd.none
    | NewSideChanged(entryId, text) -> { model with NewSides = model.NewSides.Add(entryId, text) }, Cmd.none
    | AddSide entryId ->
        match model.NewSides.TryFind entryId, model.Pantry with
        | Some text, Some pantry when text.Trim() <> "" ->
            let side = Db.newMenuSide pantry entryId text

            { model with
                MenuSides = model.MenuSides @ [ side ]
                NewSides = model.NewSides.Remove entryId },
            Cmd.batch [ fireAndForget (Db.addMenuSide side); forgetTyping ]
        | _ -> model, forgetTyping
    | RemoveSide id ->
        { model with MenuSides = model.MenuSides |> List.filter (fun s -> s.id <> id) },
        fireAndForget (Db.removeMenuSide id)
    | SetSidesDone(ids, isDone) ->
        let sides =
            model.MenuSides
            |> List.map (fun s -> if List.contains s.id ids then { s with ``done`` = (if isDone then 1 else 0) } else s)

        { model with MenuSides = sides }, Cmd.batch [ for id in ids -> fireAndForget (Db.setMenuSideDone id isDone) ]
    // Every write below is applied to the model first and persisted second,
    // so the UI moves with the tap; the watched queries confirm a beat later.
    // Lists are kept in the order the queries use, so that confirmation
    // changes nothing on screen.
    | AddToShoppingList id ->
        match findRecipe id model.Recipes with
        | Some recipe when Db.allIngredientsPresent model.ShoppingLists model.ShoppingItems (ingredientsOf recipe) ->
            // Probably a double tap; ask before doubling the quantities.
            { model with PendingShoppingAdd = Some id }, Cmd.none
        | Some recipe -> addToShoppingListWithToast recipe model
        | None -> model, Cmd.none
    | AddToShoppingListAnyway id ->
        match findRecipe id model.Recipes with
        | Some recipe -> addToShoppingListWithToast recipe model
        | None -> { model with PendingShoppingAdd = None }, Cmd.none
    | CancelShoppingAdd -> { model with PendingShoppingAdd = None }, Cmd.none
    | AddToMenu id ->
        match findRecipe id model.Recipes with
        | None -> model, Cmd.none
        | Some recipe ->
            let menus, entries, plan = Db.planMenuAdd recipe.pantry_id (userId model) model.Menus model.MenuRecipes id
            let menu = List.head menus
            let model = { model with Menus = menus; MenuRecipes = entries }

            // The ingredients go on the grocery list too, unless they are all
            // there already (adding again would double the quantities).
            let ingredients = ingredientsOf recipe

            let model, shoppingCmd, where =
                if ingredients.IsEmpty then
                    model, Cmd.none, menu.name
                elif Db.allIngredientsPresent model.ShoppingLists model.ShoppingItems ingredients then
                    model, Cmd.none, $"{menu.name} (ingredients already on the list)"
                else
                    let model, cmd = addToShoppingList recipe model
                    model, cmd, $"{menu.name} and {(List.head model.ShoppingLists).name}"

            let model, showToast = toast $"\"{recipe.title}\" added to {where}" model
            model, Cmd.batch [ fireAndForget (Db.addToMenu plan); shoppingCmd; showToast ]
    | PrintMenu ->
        match currentMenu model with
        | Some menu ->
            let entries =
                currentMenuEntries model
                |> List.map (fun (e, r) ->
                    { Print.Title = r.title
                      Print.Sides = model.MenuSides |> List.filter (fun s -> s.menu_recipe_id = e.id) |> List.map (fun s -> s.name) })

            model, Cmd.ofEffect (fun _ -> Print.menu menu.name entries)
        | None -> model, Cmd.none
    | ConfirmMenuRemove id -> { model with PendingMenuRemove = Some id }, Cmd.none
    | CancelMenuRemove -> { model with PendingMenuRemove = None }, Cmd.none
    | RemoveFromMenu id ->
        { model with
            MenuRecipes = model.MenuRecipes |> List.filter (fun e -> e.id <> id)
            MenuSides = model.MenuSides |> List.filter (fun s -> s.menu_recipe_id <> id)
            PendingMenuRemove = None },
        fireAndForget (Db.removeMenuRecipe id)
    | NewItemChanged text -> { model with NewItem = text }, Cmd.none
    | AddNewItem ->
        if model.NewItem.Trim() = "" then
            model, forgetTyping
        else
            match model.Pantry with
            | None -> model, forgetTyping
            | Some pantry ->
                let lists, items, plan =
                    Db.planFreeItemAdd pantry (userId model) model.ShoppingLists model.ShoppingItems model.NewItem

                { model with ShoppingLists = lists; ShoppingItems = items; NewItem = "" },
                Cmd.batch [ fireAndForget (Db.addToShoppingList plan); forgetTyping ]
    | SetShoppingItemDone(id, isDone) ->
        let items =
            model.ShoppingItems
            |> List.map (fun i -> if i.id = id then { i with ``done`` = (if isDone then 1 else 0) } else i)
            |> List.sortBy (fun i -> i.``done``, i.created_at, i.id)

        { model with ShoppingItems = items }
        |> withUndo (Grocery id) isDone (fireAndForget (Db.setShoppingItemDone id isDone))
    | StartEditItem id ->
        match model.ShoppingItems |> List.tryFind (fun i -> i.id = id) with
        | Some item -> { model with EditingItem = Some(id, Shared.ShoppingItem.text item.quantity item.unit item.name) }, Cmd.none
        | None -> model, Cmd.none
    | EditItemChanged text ->
        match model.EditingItem with
        | Some(id, _) -> { model with EditingItem = Some(id, text) }, Cmd.none
        | None -> model, Cmd.none
    // A blank edit is a cancel; there is no way to delete from here.
    | SaveEditItem ->
        match model.EditingItem with
        | Some(id, text) when text.Trim() <> "" ->
            match model.ShoppingItems |> List.tryFind (fun i -> i.id = id) with
            | Some item when text.Trim() <> Shared.ShoppingItem.text item.quantity item.unit item.name ->
                let quantity, unit, name = Shared.ShoppingItem.edit item.quantity item.unit text

                let items =
                    model.ShoppingItems
                    |> List.map (fun i -> if i.id = id then { i with name = name; quantity = quantity; unit = unit } else i)

                { model with ShoppingItems = items; EditingItem = None },
                Cmd.batch [ fireAndForget (Db.updateShoppingItem id name quantity unit); forgetTyping ]
            | _ -> { model with EditingItem = None }, forgetTyping
        | Some _ -> { model with EditingItem = None }, forgetTyping
        | None -> model, Cmd.none
    | CancelEditItem -> { model with EditingItem = None }, forgetTyping
    | SwipeItem id -> { model with SwipedItem = id }, Cmd.none
    | StartGrouping id ->
        match model.ShoppingItems |> List.tryFind (fun i -> i.id = id) with
        | Some item ->
            { model with
                SwipedItem = None
                EditingItem = None
                Grouping = Some { Selected = [ id ]; Name = item.name; StartedFrom = item.name } },
            Cmd.none
        | None -> { model with SwipedItem = None }, Cmd.none
    | ToggleGroupItem id ->
        match model.Grouping with
        | Some g ->
            let selected =
                if List.contains id g.Selected then
                    g.Selected |> List.filter ((<>) id)
                else
                    g.Selected @ [ id ]

            { model with Grouping = Some { g with Selected = selected } }, Cmd.none
        | None -> model, Cmd.none
    | GroupNameChanged name ->
        match model.Grouping with
        | Some g -> { model with Grouping = Some { g with Name = name } }, Cmd.none
        | None -> model, Cmd.none
    | CancelGrouping -> { model with Grouping = None }, forgetTyping
    | ConfirmGrouping ->
        match model.Grouping, model.Pantry with
        | Some g, Some pantry when canGroup g ->
            // The picked rows are marked as grouped before the group is
            // planned, so it can't be topped up into one of the rows going
            // under it; the mark becomes the group's id once it has one.
            let pending = "grouping"

            let marked =
                model.ShoppingItems
                |> List.map (fun i -> if List.contains i.id g.Selected then { i with group_id = pending } else i)

            let lists, items, plan =
                Db.planFreeItemAdd pantry (userId model) model.ShoppingLists marked g.Name

            match plan.Inserted with
            | group :: _ ->
                let items = items |> List.map (fun i -> if i.group_id = pending then { i with group_id = group.id } else i)
                let model = { model with ShoppingLists = lists; ShoppingItems = items; Grouping = None }
                let model, showToast = toast $"Grouped {g.Selected.Length} into \"{g.Name.Trim()}\"" model
                model, Cmd.batch [ fireAndForget (Db.groupShoppingItems g.Selected group.id plan); forgetTyping; showToast ]
            | [] -> { model with Grouping = None }, forgetTyping
        | _ -> model, Cmd.none
    | Ungroup id ->
        let items =
            model.ShoppingItems
            |> List.filter (fun i -> i.id <> id)
            |> List.map (fun i -> if i.group_id = id then { i with group_id = "" } else i)

        { model with ShoppingItems = items; SwipedItem = None }, fireAndForget (Db.ungroupShoppingItem id)
    | NewPurchaseChanged text -> { model with NewPurchase = text }, Cmd.none
    | AddPurchase ->
        match model.NewPurchase.Trim(), Shared.Purchase.link model.NewPurchase, model.Pantry with
        | "", _, _
        | _, _, None -> model, forgetTyping
        // What was typed stays put, to be made into one.
        | _, None, _ -> toast "That isn't a link" model
        | _, Some url, Some pantry ->
            let plan = Db.planPurchaseAdd pantry (userId model) model.PurchaseLists url

            { model with
                PurchaseLists = Option.toList plan.NewPurchaseList @ model.PurchaseLists
                Purchases = plan.Purchase :: model.Purchases
                NewPurchase = "" }
            // Puts the new row in its place.
            |> withPurchase plan.Purchase.id id,
            Cmd.batch [ fireAndForget (Db.addPurchase plan); forgetTyping ]
    | SetPurchaseDone(id, isDone) ->
        withPurchase id (fun p -> { p with ``done`` = (if isDone then 1 else 0) }) model
        |> withUndo (Bought id) isDone (fireAndForget (Db.setPurchaseDone id isDone))
    | StartEditPurchase id ->
        match findPurchase id model with
        | Some p ->
            { model with SwipedItem = None; EditingPurchase = Some { PurchaseId = id; NameDraft = p.name; PriceDraft = p.price } }, Cmd.none
        | None -> model, Cmd.none
    | EditPurchaseName text ->
        { model with EditingPurchase = model.EditingPurchase |> Option.map (fun e -> { e with NameDraft = text }) }, Cmd.none
    | EditPurchasePrice text ->
        { model with EditingPurchase = model.EditingPurchase |> Option.map (fun e -> { e with PriceDraft = text }) }, Cmd.none
    | SaveEditPurchase ->
        match model.EditingPurchase with
        | Some e when e.PriceDraft.Trim() <> "" && (Shared.Purchase.cents e.PriceDraft).IsNone ->
            toast "That isn't a price" model
        | Some e ->
            let name = e.NameDraft.Trim()
            let price = Shared.Purchase.price e.PriceDraft

            { model with EditingPurchase = None }
            |> withPurchase e.PurchaseId (fun p -> { p with name = name; price = price }),
            Cmd.batch [ fireAndForget (Db.updatePurchase e.PurchaseId name price); forgetTyping ]
        | None -> model, Cmd.none
    | CancelEditPurchase -> { model with EditingPurchase = None }, forgetTyping
    | RecheckPurchase id ->
        { model with EditingPurchase = None }
        |> withPurchase id (fun p -> { p with status = Shared.Purchase.Pending }),
        Cmd.batch [ fireAndForget (Db.recheckPurchase id); forgetTyping ]
    | ConfirmPurchaseRemove id -> { model with PendingPurchaseRemove = Some id }, Cmd.none
    | CancelPurchaseRemove -> { model with PendingPurchaseRemove = None }, Cmd.none
    | RemovePurchase id ->
        { model with
            Purchases = model.Purchases |> List.filter (fun p -> p.id <> id)
            PendingPurchaseRemove = None },
        fireAndForget (Db.removePurchase id)
    | ConfirmArchive what -> { model with PendingArchive = Some what }, Cmd.none
    | CancelArchive -> { model with PendingArchive = None }, Cmd.none
    // The model only holds live lists and menus, so dropping the current one
    // is what the watched query will show once the archive lands.
    | Archive CurrentShoppingList ->
        match currentList model with
        | Some list ->
            { model with
                ShoppingLists = model.ShoppingLists |> List.filter (fun l -> l.id <> list.id)
                NewItem = ""
                EditingItem = None
                SwipedItem = None
                Grouping = None
                PendingArchive = None },
            fireAndForget (Db.archiveShoppingList list.id)
        | None -> { model with PendingArchive = None }, Cmd.none
    | Archive CurrentMenu ->
        match currentMenu model with
        | Some menu ->
            { model with
                Menus = model.Menus |> List.filter (fun m -> m.id <> menu.id)
                NewSides = Map.empty
                PendingArchive = None },
            fireAndForget (Db.archiveMenu menu.id)
        | None -> { model with PendingArchive = None }, Cmd.none
    | Archive CurrentPurchaseList ->
        match currentPurchaseList model with
        | Some list ->
            { model with
                PurchaseLists = model.PurchaseLists |> List.filter (fun l -> l.id <> list.id)
                EditingPurchase = None
                SwipedItem = None
                PendingArchive = None },
            fireAndForget (Db.archivePurchaseList list.id)
        | None -> { model with PendingArchive = None }, Cmd.none
    | OpenNewRecipe -> { model with NewRecipe = Some { Title = ""; Body = "" } }, Cmd.none
    | CloseNewRecipe -> { model with NewRecipe = None }, Cmd.none
    | NewTitleChanged title ->
        { model with NewRecipe = model.NewRecipe |> Option.map (fun r -> { r with Title = title }) }, Cmd.none
    | NewBodyChanged body ->
        { model with NewRecipe = model.NewRecipe |> Option.map (fun r -> { r with Body = body }) }, Cmd.none
    | AddRecipe ->
        match model.NewRecipe, model.Pantry with
        | Some r, Some pantry when r.Title.Trim() <> "" ->
            let recipe = Db.newRecipe pantry (userId model) (r.Title.Trim()) r.Body

            { model with
                NewRecipe = None
                Recipes = recipe :: model.Recipes },
            fireAndForget (Db.addRecipe recipe)
        | _ -> model, Cmd.none
    | EditTitleChanged title ->
        { model with Edit = model.Edit |> Option.map (fun r -> { r with Title = title }) }, Cmd.none
    | EditBodyChanged body ->
        { model with Edit = model.Edit |> Option.map (fun r -> { r with Body = body }) }, Cmd.none
    | SelectDetailTab tab -> { model with DetailTab = tab }, Cmd.none
    | SaveRecipe id ->
        match model.Edit with
        | Some r when r.Title.Trim() <> "" ->
            let title = r.Title.Trim()

            let recipes =
                model.Recipes
                |> List.map (fun x -> if x.id = id then { x with title = title; body = r.Body } else x)

            let model, showToast = toast $"\"{title}\" saved" { model with Recipes = recipes }
            model, Cmd.batch [ fireAndForget (Db.updateRecipe id title r.Body); showToast ]
        | _ -> model, Cmd.none
    | ConfirmDelete id -> { model with PendingDelete = Some id }, Cmd.none
    | CancelDelete -> { model with PendingDelete = None }, Cmd.none
    | DeleteRecipe id ->
        if model.Page <> RecipeList then Router.navigate []

        { model with
            Page = RecipeList
            Edit = None
            PendingDelete = None
            Recipes = model.Recipes |> List.filter (fun r -> r.id <> id)
            RecipeTags = model.RecipeTags |> List.filter (fun l -> l.recipe_id <> id)
            MenuRecipes = model.MenuRecipes |> List.filter (fun e -> e.recipe_id <> id)
            MenuSides =
                let gone =
                    model.MenuRecipes
                    |> List.filter (fun e -> e.recipe_id = id)
                    |> List.map (fun e -> e.id)
                    |> Set.ofList

                model.MenuSides |> List.filter (fun s -> not (gone.Contains s.menu_recipe_id)) },
        fireAndForget (Db.deleteRecipe id)
    // `refresh` does the rest: it drops what belonged to the pantry being left
    // and refills the lists from the new one.
    | SelectPantry id -> refresh { model with Pantry = id }, Cmd.none
    | EditPantryName text -> { model with PantryNameEdit = Some text }, Cmd.none
    | SavePantryName ->
        match currentPantry model, model.PantryNameEdit with
        | Some pantry, Some typed when Shared.Pantry.cleanName typed <> pantry.name ->
            let name = Shared.Pantry.cleanName typed

            let model =
                { model with
                    PantryNameEdit = None
                    Pantries =
                        model.Pantries
                        |> List.map (fun p -> if p.id = pantry.id then { p with name = name } else p) }

            let model, showToast = toast $"Pantry renamed to \"{name}\"" model
            model, Cmd.batch [ fireAndForget (Db.renamePantry pantry.id name); showToast; forgetTyping ]
        // Nothing typed, or nothing changed: the field just closes.
        | _ -> { model with PantryNameEdit = None }, forgetTyping
    | ToggleGroupByAisle -> setAisleView { model.AisleView with Grouped = not model.AisleView.Grouped } model
    | FoldAisle(ids, folded) ->
        setAisleView { model.AisleView with Folded = mark ids folded model.AisleView.Folded } model
    | CrossAisle(ids, crossed) ->
        setAisleView
            { model.AisleView with
                Folded = mark ids crossed model.AisleView.Folded
                Crossed = mark ids crossed model.AisleView.Crossed }
            model
    | LookUpAisles(pantry, items) ->
        let store = pantry.walmart_store
        let items = items |> List.map Shared.Aisle.key

        { model with
            AisleLookups = items |> List.fold (fun all item -> Map.add (store, item) Looking all) model.AisleLookups },
        Cmd.batch
            [ for item in items ->
                  Cmd.OfPromise.either (Db.lookUpAisle pantry.id) item (fun answer -> AisleLookedUp(store, item, answer)) (fun err ->
                      console.error err
                      AisleLookedUp(store, item, { Aisle = ""; Why = "couldn't connect" })) ]
    | AisleLookedUp(store, item, answer) ->
        { model with AisleLookups = Map.add (store, item) (Looked answer) model.AisleLookups }, Cmd.none
    | StartStoreSearch -> { model with StoreSearch = Some { Typed = ""; Searching = false; Found = None } }, Cmd.none
    | StoreSearchChanged text ->
        { model with StoreSearch = model.StoreSearch |> Option.map (fun s -> { s with Typed = text }) }, Cmd.none
    | SearchStores ->
        match model.StoreSearch with
        | Some s when s.Typed.Trim() <> "" && not s.Searching ->
            { model with StoreSearch = Some { s with Searching = true; Found = None } },
            Cmd.OfPromise.either Db.findStores s.Typed (Some >> StoresFound) (fun err ->
                console.error err
                StoresFound None)
        | _ -> model, Cmd.none
    | StoresFound found ->
        match model.StoreSearch, found with
        // Cancelled, or gone to another page, before they came.
        | None, _ -> model, Cmd.none
        | Some s, Some stores -> { model with StoreSearch = Some { s with Searching = false; Found = Some stores } }, Cmd.none
        | Some s, None ->
            toast "Couldn't look for stores. Check your connection." { model with StoreSearch = Some { s with Searching = false } }
    | CancelStoreSearch -> { model with StoreSearch = None }, forgetTyping
    | PickStore store ->
        match currentPantry model with
        | Some pantry ->
            { model with
                StoreSearch = None
                Pantries =
                    model.Pantries
                    |> List.map (fun p ->
                        if p.id = pantry.id then
                            { p with walmart_store = store.Id; walmart_address = store.Address }
                        else
                            p) },
            Cmd.batch [ fireAndForget (Db.setHomeStore pantry.id store); forgetTyping ]
        | None -> model, Cmd.none
    | SharePantryCode ->
        match model.Pantry with
        | None -> model, Cmd.none
        | Some id ->
            let name =
                currentPantry model
                |> Option.map (fun p -> p.name)
                |> Option.defaultValue Shared.Pantry.DefaultName

            model,
            Cmd.ofEffect (fun _ ->
                Qr.toDataUrl id
                |> Promise.bind (Qr.share "pantry-code.png" $"Join {name}" $"Scan this in Plaintext Pantry to join {name}.")
                |> Promise.catch (fun err -> console.error err)
                |> Promise.start)
    | StartScan -> { model with Scanning = true }, Cmd.none
    | StopScan -> { model with Scanning = false }, Cmd.none
    | ScanFailed message -> toast message { model with Scanning = false }
    | Scanned text ->
        let id = text.Trim()
        let model = { model with Scanning = false }

        if not (Shared.Pantry.isId id) then
            toast "That code isn't a pantry" model
        else
            match myMemberships model |> List.tryFind (fun m -> m.pantry_id = id) with
            | Some asked when asked.status = Shared.Pantry.Approved -> toast "You are in that pantry already" model
            | Some _ -> toast "You have asked to join that one; it is still waiting for approval" model
            | None ->
                match model.Session with
                | SignedIn user ->
                    // The pantry itself arrives on the next sync, along with
                    // whatever its owner does about this.
                    let model, showToast = toast "Asked to join. Waiting for the owner to approve it." model
                    model, Cmd.batch [ fireAndForget (Db.joinPantry id user); showToast ]
                | _ -> model, Cmd.none
    | ApproveMember id ->
        let members =
            model.Members
            |> List.map (fun m -> if m.id = id then { m with status = Shared.Pantry.Approved } else m)

        let who =
            model.Members
            |> List.tryFind (fun m -> m.id = id)
            |> Option.map (fun m -> Shared.Pantry.memberName m.name m.email m.user_id)
            |> Option.defaultValue "They"

        let model, showToast = toast $"{who} is in" (refresh { model with Members = members })
        model, Cmd.batch [ fireAndForget (Db.approveMember id); showToast ]
    | ConfirmMemberRemove id -> { model with PendingMemberRemove = Some id }, Cmd.none
    | CancelMemberRemove -> { model with PendingMemberRemove = None }, Cmd.none
    | RemoveMember id ->
        let members = model.Members |> List.filter (fun m -> m.id <> id)

        refresh
            { model with
                Members = members
                PendingMemberRemove = None },
        fireAndForget (Db.removeMember id)
    | ToggleMenu -> { model with MenuOpen = not model.MenuOpen }, Cmd.none
    | UpdateAvailable reload -> { model with Update = Some reload }, Cmd.none
    | HideToast seq ->
        match model.Toast with
        | Some t when t.Seq = seq -> { model with Toast = Some { t with Leaving = true } }, after toastAnimationMs (RemoveToast seq)
        | _ -> model, Cmd.none
    | RemoveToast seq ->
        match model.Toast with
        | Some t when t.Seq = seq -> { model with Toast = None }, Cmd.none
        | _ -> model, Cmd.none
    | Ignore -> model, Cmd.none

/// Every page the app shows is counted once, here, rather than at each place
/// that sets `Page`. A link, the back button, and the redirect that follows
/// working out who is signed in all end the same way - the page is not the
/// one it was - and this is the only place that sees all three.
///
/// The page the app opened on is counted when the session settles rather than
/// at start-up, because until then it is not known which page that is: a
/// visitor with no session is on their way to /login, and counting the
/// recipe list they were pointed at would be counting a page nobody saw.
let update msg model =
    let updated, cmd = updateModel msg model
    let opened = model.Session = Checking && updated.Session <> Checking

    if updated.Page = model.Page && not opened then
        updated, cmd
    else
        updated, Cmd.batch [ cmd; countPage updated.Page ]

/// Props for an anchor that navigates in-app (real href, so open-in-new-tab still works).
let private linkProps (className: string) dispatch (segments: string list) =
    [ prop.href (Router.format segments)
      prop.className className
      prop.onClick (fun e ->
          e.preventDefault ()
          Router.navigate segments
          dispatch (UrlChanged segments)) ]

let private linkWith (className: string) dispatch (segments: string list) (text: string) =
    Html.a (linkProps className dispatch segments @ [ prop.text text ])

let private link dispatch = linkWith "" dispatch

/// Which nav link is highlighted for a page.
let private onRecipes page =
    match page with
    | RecipeList
    | RecipeDetail _ -> true
    | _ -> false

/// The app's line icons: a 24-unit box, stroked in the current colour, so each
/// takes its size and colour from whatever it sits in.
let private icon (className: string) (paths: string list) =
    Svg.svg
        [ svg.className className
          svg.viewBox (0, 0, 24, 24)
          svg.fill "none"
          svg.stroke "currentColor"
          svg.strokeWidth 1.6
          svg.strokeLineCap "round"
          svg.strokeLineJoin "round"
          svg.custom ("aria-hidden", "true")
          svg.children [ for d in paths -> Svg.path [ svg.d d ] ] ]

/// A cog: eight teeth round a hole (Heroicons' cog-6-tooth, MIT).
let private cogIcon =
    icon
        "h-4 w-4"
        [ "M9.594 3.94c.09-.542.56-.94 1.11-.94h2.593c.55 0 1.02.398 1.11.94l.213 1.281c.063.374.313.686.645.87.074.04.147.083.22.127.325.196.72.257 1.075.124l1.217-.456a1.125 1.125 0 0 1 1.37.49l1.296 2.247a1.125 1.125 0 0 1-.26 1.431l-1.003.827c-.293.24-.438.613-.431.992a6.759 6.759 0 0 1 0 .255c-.007.378.138.75.43.99l1.005.828c.424.35.534.955.26 1.43l-1.298 2.247a1.125 1.125 0 0 1-1.369.491l-1.217-.456c-.355-.133-.75-.072-1.076.124a6.57 6.57 0 0 1-.22.128c-.331.183-.581.495-.644.869l-.213 1.28c-.09.543-.56.941-1.11.941h-2.594c-.55 0-1.019-.398-1.11-.94l-.213-1.281c-.062-.374-.312-.686-.644-.87a6.52 6.52 0 0 1-.22-.127c-.325-.196-.72-.257-1.076-.124l-1.217.456a1.125 1.125 0 0 1-1.369-.49l-1.297-2.247a1.125 1.125 0 0 1 .26-1.431l1.004-.827c.292-.24.437-.613.43-.992a6.932 6.932 0 0 1 0-.255c.007-.378-.138-.75-.43-.99l-1.004-.828a1.125 1.125 0 0 1-.26-1.43l1.297-2.247a1.125 1.125 0 0 1 1.37-.491l1.216.456c.356.133.751.072 1.076-.124.072-.044.146-.087.22-.128.332-.183.582-.495.644-.869l.214-1.281Z"
          "M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z" ]

/// Out of the box and away: the share sheet.
let private shareIcon =
    icon "h-4 w-4" [ "M4 16.5v2A2.5 2.5 0 0 0 6.5 21h11a2.5 2.5 0 0 0 2.5-2.5v-2"; "M16 8l-4-4-4 4"; "M12 4v12" ]

/// A camera, for reading someone else's code.
let private cameraIcon =
    icon
        "h-4 w-4"
        [ "M4 9a2 2 0 0 1 2-2h1.5l1-1.5h5l1 1.5H18a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V9Z"
          "M15 13a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z" ]

/// The pantry picker: a plain `select`, borrowing the tag chips' border so it
/// sits in the header without inventing a new shape. A pantry still waiting on
/// its owner says so and can't be picked - none of its rows are here to show -
/// which is the whole point of listing it.
let private pantrySelect (className: string) (choices: PantryChoice list) (selected: string option) dispatch =
    Html.select
        [ prop.className (
              "border border-gray-300 bg-white px-2 py-0.5 text-sm text-gray-700 hover:bg-gray-50 "
              + className
          )
          prop.ariaLabel "Pantry"
          prop.value (defaultArg selected "")
          prop.onChange (fun (value: string) ->
              dispatch (SelectPantry(if value = "" then None else Some value)))
          prop.children
              [ // Nothing to pick until the first sync brings a pantry down.
                if selected.IsNone then
                    Html.option [ prop.value ""; prop.text "Select a pantry" ]

                for choice in choices do
                    Html.option
                        [ prop.key choice.Id
                          prop.value choice.Id
                          prop.disabled (not choice.Approved)
                          prop.text (
                              Shared.Pantry.label choice.Name choice.Id
                              + (if choice.Approved then "" else " (pending approval)")
                          ) ] ] ]

/// Circular arrows (Heroicons' arrow-path, MIT).
let private syncIcon =
    icon
        "h-4 w-4"
        [ "M20 10a8 8 0 0 0-13.7-4.6L3 8.5"
          "M3 4.5V9h4.5"
          "M4 14a8 8 0 0 0 13.7 4.6L21 15.5"
          "M21 19.5V15h-4.5" ]

/// "Sync": pull down whatever is new, now.
///
/// Everything else that reconnects does so because the app guessed it had
/// fallen behind - coming back to the foreground, moving to another screen.
/// This is the one that asks, for the times the guessing was wrong, and it
/// says what happened: the arrows turn while it waits, and a toast says
/// either "Up to date" or that it couldn't.
///
/// Borrows the pantry picker's border so the two sit together as one control
/// wherever they land, side by side in the header or stacked in the sheet.
let private syncButton (className: string) (syncing: bool) dispatch =
    Html.button
        [ prop.type' "button"
          prop.className (
              "flex shrink-0 items-center gap-1.5 border border-gray-300 bg-white px-2 py-0.5 text-sm text-gray-700 "
              + "hover:bg-gray-50 disabled:opacity-60 "
              + className
          )
          prop.title "Pull down the latest changes"
          prop.disabled syncing
          prop.onClick (fun _ -> dispatch Resync)
          prop.children
              [ Html.span [ prop.className (if syncing then "spin" else ""); prop.children [ syncIcon ] ]
                Html.span [ prop.text (if syncing then "Syncing…" else "Sync") ] ] ]

/// The way to the settings page, beside the pantry it is about.
let private settingsCog (className: string) (isActive: bool) dispatch =
    Html.a (
        linkProps
            ("shrink-0 " + className + " " + (if isActive then "text-gray-900" else "text-gray-500 hover:text-gray-900"))
            dispatch
            [ "settings" ]
        @ [ prop.ariaLabel "Pantry settings"; prop.title "Pantry settings"; prop.children [ cogIcon ] ]
    )

/// Desktop: the bar across the top. It carries the pantry's name and the
/// signed-in address, so it needs room; under `lg` (1024px) it was folding
/// "Shopping list" and "Sign out" onto second lines, and the phone layout -
/// `mobileMenu` - is the better answer at that width. That breakpoint is where
/// the whole layout turns over, here and everywhere else `lg:` appears.
let private navBar (page: Page) (user: Shared.User) (choices: PantryChoice list) (pantry: string option) (syncing: bool) dispatch =
    // `nav-link` (index.css) reserves the bold width from a hidden copy of the
    // text in `data-text`, so the active link going bold shifts nothing.
    let navLink segments (text: string) isActive =
        Html.a (
            linkProps
                ("nav-link " + if isActive then "font-semibold text-gray-900" else "text-gray-500 hover:text-gray-900")
                dispatch
                segments
            @ [ prop.text text; prop.custom ("data-text", text) ]
        )

    Html.nav
        [ prop.className "hidden items-center gap-6 border-b border-gray-200 px-4 py-3 lg:flex"
          prop.children
              [ // Just the door, no wordmark, at the top left.
                Html.a
                    [ prop.href "/"
                      // Sits a little tighter to "Recipes" than the links do to each other.
                      prop.className "-mr-2"
                      prop.ariaLabel "Plaintext Pantry"
                      prop.onClick (fun e ->
                          e.preventDefault ()
                          Router.navigate []
                          dispatch (UrlChanged []))
                      prop.children [ Html.img [ prop.src "/brand/icon.png"; prop.alt ""; prop.className "h-5 w-5" ] ] ]
                navLink [] "Recipes" (onRecipes page)
                navLink [ "groceries" ] "Groceries" (page = Groceries)
                navLink [ "menu" ] "Menu" (page = Menu)
                navLink [ "shopping-list" ] "Shopping list" (page = Purchases)
                pantrySelect "ml-auto" choices pantry dispatch
                syncButton "" syncing dispatch
                settingsCog "" (page = Settings) dispatch
                Html.span [ prop.className "text-sm text-gray-500"; prop.text user.Email ]
                Html.button
                    [ prop.className "text-sm text-gray-500 hover:text-gray-900"
                      prop.text "Sign out"
                      prop.onClick (fun _ -> dispatch SignOut) ] ] ]

/// Phones, and any window under `lg`: no top bar. The logo sits bottom-right
/// (the one round button in the app) and toggles a bottom sheet holding the
/// same links. Navigating closes it (see UrlChanged).
let private mobileMenu (page: Page) (user: Shared.User) (choices: PantryChoice list) (pantry: string option) (syncing: bool) (isOpen: bool) dispatch =
    let navLink segments text isActive =
        linkWith
            ("block py-3 text-lg " + if isActive then "font-semibold text-gray-900" else "text-gray-600")
            dispatch
            segments
            text

    Html.div
        [ prop.className "lg:hidden"
          prop.children
              [ if isOpen then
                    Html.div
                        [ prop.className "fade-in fixed inset-0 z-30 bg-black/30"
                          prop.ariaHidden true
                          prop.onClick (fun _ -> dispatch ToggleMenu) ]
                    Html.nav
                        [ prop.className
                              "sheet-in fixed inset-x-0 bottom-0 z-40 border-t border-gray-200 bg-white px-6 pt-4 pb-safe-16"
                          prop.children
                              [ navLink [] "Recipes" (onRecipes page)
                                navLink [ "groceries" ] "Groceries" (page = Groceries)
                                navLink [ "menu" ] "Menu" (page = Menu)
                                navLink [ "shopping-list" ] "Shopping list" (page = Purchases)
                                // Under the links, where the header's top-right
                                // corner lands on a phone. The cog keeps its
                                // place beside the pantry.
                                Html.div
                                    [ prop.className "mt-3 flex items-center gap-3"
                                      prop.children
                                          [ pantrySelect "min-w-0 flex-1" choices pantry dispatch
                                            settingsCog "p-1" (page = Settings) dispatch ] ]
                                // Under the pantry it is about: a full-width
                                // tap target, since this is a phone and the
                                // sheet has the room.
                                syncButton "mt-2 w-full justify-center py-2" syncing dispatch
                                Html.div
                                    [ prop.className "mt-3 flex items-center justify-between border-t border-gray-200 pt-4"
                                      prop.children
                                          [ Html.span [ prop.className "text-sm text-gray-500"; prop.text user.Email ]
                                            Html.button
                                                [ prop.className "text-sm text-gray-500"
                                                  prop.text "Sign out"
                                                  prop.onClick (fun _ -> dispatch SignOut) ] ] ] ] ]
                Html.button
                    [ prop.className
                          "fixed right-4 bottom-safe-4 z-50 flex h-9 w-9 items-center justify-center rounded-full bg-white shadow-lg shadow-black/15"
                      prop.ariaLabel (if isOpen then "Close menu" else "Open menu")
                      prop.ariaExpanded isOpen
                      // Toggle on finger-down, not on the click that follows the
                      // finger lifting: the sheet is already moving by the time a
                      // click would have fired. Keyboard activation still comes
                      // through as a click, with no pointer (detail = 0).
                      prop.onPointerDown (fun _ -> dispatch ToggleMenu)
                      prop.onClick (fun e -> if e.detail = 0 then dispatch ToggleMenu)
                      prop.children [ Html.img [ prop.src "/brand/icon.png"; prop.alt ""; prop.className "h-5 w-5" ] ] ] ] ]

/// Terms · Privacy · joebad.com, under the pages that render outside the shell.
let private legalFooter dispatch =
    let item = linkWith "hover:text-gray-900 transition-colors" dispatch
    let dot = Html.span [ prop.ariaHidden true; prop.text "·" ]

    Html.footer
        [ prop.className "flex shrink-0 items-center justify-center gap-3 py-6 text-xs text-gray-500"
          prop.children
              [ item [ "terms" ] "Terms"
                dot
                item [ "privacy" ] "Privacy"
                dot
                Html.a
                    [ prop.href "https://joebad.com"
                      prop.target "_blank"
                      prop.rel "noopener noreferrer"
                      prop.className "hover:text-gray-900 transition-colors"
                      prop.text "joebad.com" ] ] ]

/// Google's "G", in a white circle so the brand colours read against the magenta button.
let private googleIcon =
    Html.span
        [ prop.className "flex h-5 w-5 shrink-0 items-center justify-center rounded-full bg-white"
          prop.children
              [ Svg.svg
                    [ svg.viewBox (0, 0, 24, 24)
                      svg.className "block h-3 w-3"
                      svg.custom ("aria-hidden", "true")
                      svg.children
                          [ Svg.path
                                [ svg.fill "#4285F4"
                                  svg.d
                                      "M22.56 12.25c0-.78-.07-1.53-.2-2.25H12v4.26h5.92c-.26 1.37-1.04 2.53-2.21 3.31v2.77h3.57c2.08-1.92 3.28-4.74 3.28-8.09z" ]
                            Svg.path
                                [ svg.fill "#34A853"
                                  svg.d
                                      "M12 23c2.97 0 5.46-.98 7.28-2.66l-3.57-2.77c-.98.66-2.23 1.06-3.71 1.06-2.86 0-5.29-1.93-6.16-4.53H2.18v2.84C3.99 20.53 7.7 23 12 23z" ]
                            Svg.path
                                [ svg.fill "#FBBC05"
                                  svg.d
                                      "M5.84 14.09c-.22-.66-.35-1.36-.35-2.09s.13-1.43.35-2.09V7.07H2.18C1.43 8.55 1 10.22 1 12s.43 3.45 1.18 4.93l2.85-2.22.81-.62z" ]
                            Svg.path
                                [ svg.fill "#EA4335"
                                  svg.d
                                      "M12 5.38c1.62 0 3.06.56 4.21 1.64l3.15-3.15C17.45 2.09 14.97 1 12 1 7.7 1 3.99 3.47 2.18 7.07l3.66 2.84c.87-2.6 3.3-4.53 6.16-4.53z" ] ] ] ] ]

/// The logo on an otherwise empty screen, with the legal footer under it:
/// the shape of every screen the app has before it has any of the user's own
/// to show. The login page, the sign-in round trip and the wait for a first
/// sync are this with different middles, so one becomes the next without the
/// page rearranging itself.
let private splashPage (middle: ReactElement list) dispatch =
    Html.main
        [ prop.className "flex min-h-screen flex-col px-4"
          prop.children
              [ Html.div
                    [ prop.className "flex flex-1 flex-col items-center justify-center gap-8"
                      prop.children (
                          Html.img
                              [ prop.src "/brand/logo.svg"; prop.alt "Plaintext Pantry"; prop.className "w-48 max-w-full" ]
                          :: middle
                      ) ]
                legalFooter dispatch ] ]

/// Shown while the app works out who is signed in - and, crucially, from the
/// tap on "Login with Google" until the browser leaves for Keycloak. A
/// browser keeps the old page on screen until the new one paints, so the
/// whole trip out to Google and back is spent looking at whatever the login
/// page last showed; make that this, and the login form is never on screen
/// again after the button is pressed. The far end of the trip opens on the
/// same screen, so the two join up.
let private loadingPage dispatch =
    splashPage [ Html.span [ prop.className "spinner"; prop.role "status"; prop.ariaLabel "Loading" ] ] dispatch

let private loginPage dispatch =
    splashPage
        [ Html.p
              [ prop.className "max-w-sm text-center text-lg text-gray-600"
                prop.text "Local-first, open source, free, minimalist recipe and grocery list manager" ]
          Html.button
              [ prop.className
                    "inline-flex items-center gap-2.5 bg-brand px-4 py-2.5 text-sm font-semibold leading-none text-white hover:shadow-md hover:shadow-brand/30"
                prop.onClick (fun _ -> dispatch SignIn)
                prop.children [ googleIcon; Html.span [ prop.className "pt-px"; prop.text "Login with Google" ] ] ] ]
        dispatch

/// Signed in with no pantry to show yet. Everything in the app belongs to one,
/// so there is nothing to put on a page until the first sync brings one down -
/// and for a brand-new account that is the pantry the server makes as it hands
/// out the first sync token, moments away.
///
/// Anyone else who lands here has had their local data cleared, or been taken
/// out of every pantry they were in; a fresh one is on its way either way, so
/// the wait is the honest thing to show. "Try again" reconnects by hand for a
/// wait that has gone on too long.
let private waitingPage (failing: bool) dispatch =
    splashPage
        [ Html.div
              [ prop.className "flex max-w-sm items-center gap-3"
                prop.children
                    [ Html.span [ prop.className "spinner shrink-0"; prop.ariaHidden true ]
                      Html.p
                          [ prop.className "text-lg text-gray-600"
                            prop.role "status"
                            prop.text (
                                if failing then
                                    "Please wait a few moments for your pantry to arrive. It needs the network, so this is waiting for that."
                                else
                                    "Please wait a few moments for your pantry to arrive."
                            ) ] ] ]
          Html.div
              [ prop.className "flex items-center gap-4 text-sm text-gray-500"
                prop.children
                    [ Html.button
                          [ prop.type' "button"
                            prop.className "hover:text-gray-900"
                            prop.text "Try again"
                            prop.onClick (fun _ -> dispatch Resync) ]
                      Html.span [ prop.ariaHidden true; prop.text "·" ]
                      Html.button
                          [ prop.type' "button"
                            prop.className "hover:text-gray-900"
                            prop.text "Sign out"
                            prop.onClick (fun _ -> dispatch SignOut) ] ] ] ]
        dispatch

/// Terms and Privacy: readable signed out, so they sit outside the nav shell.
let private legalPage (title: string) (paragraphs: ReactElement list) dispatch =
    Html.main
        [ prop.className "flex min-h-screen flex-col px-4"
          prop.children
              [ Html.div
                    [ prop.className "mx-auto w-full max-w-2xl flex-1 pt-safe-6 pb-6 text-sm leading-relaxed text-gray-800"
                      prop.children
                          [ Html.div
                                [ prop.className "mb-4 flex items-center gap-3"
                                  prop.children
                                      [ linkWith "text-gray-500 hover:text-gray-900" dispatch [] "← Back"
                                        Html.h1 [ prop.className "font-medium"; prop.text title ] ] ]
                            Html.div [ prop.className "space-y-4"; prop.children paragraphs ] ] ]
                legalFooter dispatch ] ]

let private termsPage dispatch =
    legalPage
        "Terms of Service"
        [ Html.p "Last updated: September 19, 2026"
          Html.p
              "By using Plaintext Pantry, you agree to these terms. Plaintext Pantry is a free, open source recipe and grocery list manager, provided as-is while it is being built."
          Html.p
              "You are responsible for your account and for anything done with it. Do not misuse the service, attempt to disrupt it, or access it through unauthorized means."
          Html.p
              "Your recipes are yours. Plaintext Pantry stores them only so they can sync between your devices and the assistants you connect; it claims no rights over them."
          Html.p
              "Plaintext Pantry may change, suspend, or discontinue features at any time, and does not guarantee availability or that your data will never be lost. Keep your own copies of anything you cannot afford to lose; the format is plain text so that is easy."
          Html.p
              "The service is provided \"as is\" without warranties of any kind. To the fullest extent permitted by law, Plaintext Pantry and its operators are not liable for damages arising from your use of it."
          Html.p
              "These terms may be updated from time to time. Continued use after changes take effect constitutes acceptance of the updated terms."
          Html.p
              [ prop.children
                    [ Html.text "Questions? Reach the author at "
                      Html.a
                          [ prop.href "https://joebad.com"
                            prop.target "_blank"
                            prop.rel "noopener noreferrer"
                            prop.className "text-brand underline"
                            prop.text "joebad.com" ]
                      Html.text "." ] ] ]
        dispatch

let private privacyPage dispatch =
    legalPage
        "Privacy Policy"
        [ Html.p "Last updated: December 24, 2026"
          Html.p
              "Plaintext Pantry respects your privacy. This policy describes what is collected and how it is used when you use the service."
          Html.p
              "When you sign in, Plaintext Pantry receives basic account information from your identity provider (such as your email address and name). It is used to authenticate you and to keep your data separate from everyone else's."
          Html.p
              "The recipes, menus and lists you create are stored on Plaintext Pantry's server so they can sync between your devices. They are also kept locally on each device you sign in from. Your content is not sent to third-party providers, and it is not used for anything other than serving it back to you."
          Html.p
              "There are two exceptions. When you add a product link to your shopping list, Plaintext Pantry's server opens that link to read the product's name and price. The shop sees a request from the server for that page; it is not told who you are. For an Amazon or Walmart link, the server may instead ask a product data service (Canopy or SerpApi), sending it only the shop's ID for the product."
          Html.p
              "If your pantry has a home Walmart, the names of the items on its grocery list, and of a recipe's ingredients when you look up their aisles, are sent to SerpApi, with the store's number, to find out which aisle each is in. Nothing about you or your pantry goes with them. Without a home Walmart, nothing is sent."
          Html.p
              "If you connect an AI assistant through the MCP server, that assistant can read and change your recipes and lists on your behalf. What the assistant does with them is governed by its own provider's policy; you can revoke its access at any time."
          Html.p
              "Standard technical logs (request metadata and errors) are kept to keep the service secure and reliable. Your personal information is never sold."
          Html.p
              "Data is retained for as long as needed to operate the service and as required by law. You may request account deletion by contacting the author."
          Html.p
              "This policy may be updated from time to time. Material changes will be reflected by updating the date above."
          Html.p
              [ prop.children
                    [ Html.text "Contact the author at "
                      Html.a
                          [ prop.href "https://joebad.com"
                            prop.target "_blank"
                            prop.rel "noopener noreferrer"
                            prop.className "text-brand underline"
                            prop.text "joebad.com" ]
                      Html.text "." ] ] ]
        dispatch

let private newRecipeModal (recipe: RecipeForm) (known: CooklangEditor.KnownNames) dispatch =
    let field = "w-full rounded border border-gray-300 px-2 py-1"

    Html.div
        [ prop.className "fixed inset-0 flex items-center justify-center bg-black/50"
          prop.onClick (fun _ -> dispatch CloseNewRecipe)
          prop.children
              [ Html.form
                    [ prop.className "w-full max-w-md rounded bg-white p-4 flex flex-col gap-3"
                      prop.onClick (fun e -> e.stopPropagation ())
                      prop.onSubmit (fun e ->
                          e.preventDefault ()
                          dispatch AddRecipe)
                      prop.children
                          [ Html.h2 [ prop.className "text-lg font-semibold"; prop.text "New Recipe" ]
                            Html.input
                                [ prop.className field
                                  prop.type' "text"
                                  prop.placeholder "Title"
                                  prop.autoFocus true
                                  prop.value recipe.Title
                                  prop.onChange (NewTitleChanged >> dispatch) ]
                            CooklangEditor.CooklangEditor(recipe.Body, known, "Recipe", NewBodyChanged >> dispatch)
                            Html.div
                                [ prop.className "flex justify-end gap-2"
                                  prop.children
                                      [ Html.button
                                            [ prop.type' "button"
                                              prop.className "px-3 py-1 text-gray-600 hover:text-gray-900"
                                              prop.text "Cancel"
                                              prop.onClick (fun _ -> dispatch CloseNewRecipe) ]
                                        Html.button
                                            [ prop.type' "submit"
                                              prop.className "bg-blue-600 px-3 py-1 text-white hover:bg-blue-700"
                                              prop.text "Save" ] ] ] ] ] ] ]

/// The confirm button's look: destructive, or an ordinary go-ahead.
type private Confirm =
    | Danger
    | Primary

/// A question with Cancel and one action. Clicking the backdrop cancels.
let private confirmModal (question: string) (action: string) (kind: Confirm) (onCancel: Msg) (onConfirm: Msg) dispatch =
    Html.div
        [ prop.className "fixed inset-0 z-50 flex items-center justify-center bg-black/50"
          prop.onClick (fun _ -> dispatch onCancel)
          prop.children
              [ Html.div
                    [ prop.className "w-full max-w-sm rounded bg-white p-4 flex flex-col gap-3"
                      prop.onClick (fun e -> e.stopPropagation ())
                      prop.children
                          [ Html.p [ prop.text question ]
                            Html.div
                                [ prop.className "flex justify-end gap-2"
                                  prop.children
                                      [ Html.button
                                            [ prop.type' "button"
                                              prop.className "px-3 py-1 text-gray-600 hover:text-gray-900"
                                              prop.text "Cancel"
                                              prop.autoFocus true
                                              prop.onClick (fun _ -> dispatch onCancel) ]
                                        Html.button
                                            [ prop.type' "button"
                                              prop.className (
                                                  match kind with
                                                  | Danger -> "bg-red-600 px-3 py-1 text-white hover:bg-red-700"
                                                  | Primary -> "bg-blue-600 px-3 py-1 text-white hover:bg-blue-700"
                                              )
                                              prop.text action
                                              prop.onClick (fun _ -> dispatch onConfirm) ] ] ] ] ] ] ]

let private confirmDeleteModal (recipe: Recipe) dispatch =
    confirmModal $"Delete \"{recipe.title}\"?" "Delete" Danger CancelDelete (DeleteRecipe recipe.id) dispatch

/// Deleting a tag is not about one recipe, so the question says how many it
/// is about to come off.
let private confirmTagDeleteModal (tag: Tag) (recipes: int) dispatch =
    let where =
        match recipes with
        | 0 -> "It is on no recipes."
        | 1 -> "It will come off 1 recipe."
        | n -> $"It will come off {n} recipes."

    confirmModal $"Delete the tag \"{tag.name}\"? {where}" "Delete" Danger CancelTagDelete (DeleteTag tag.id) dispatch

/// The note beside a row saying where it came from: "(Added by Joe)", and on
/// the grocery list the recipes the item is called for by as well. Quiet and
/// small, and on a phone on its own line under the row, indented a little, so
/// a long one doesn't push the row itself into wrapping; at md there is room
/// for it on the line. `className` carries the size and colour, which differ
/// by page. Nothing at all when there is nothing to say.
let private noteSpan (className: string) (note: string) =
    if note = "" then
        Html.none
    else
        Html.span [ prop.className ("min-w-0 truncate pl-3 lg:pl-0 " + className); prop.text note ]

/// How long the recipe takes from starting to cook to it reaching the table,
/// right of its title: "(45min)". Quiet and grey, like the note beside it.
///
/// An inline span, with its own leading space, so it is part of the title's
/// run of text rather than a column beside it: a title too long for the line
/// wraps and takes the time with it, instead of the time holding its own
/// place at the right and squeezing the title into wrapping sooner.
///
/// Nothing at all when the recipe gives nothing to work it out from (see
/// `Cooklang.totalMinutes`): a guess at how long dinner takes is worse than
/// no figure, and the row reads the same as it always did until someone
/// writes a `time:` line or a `~{20%minutes}` timer into the recipe.
let private timeBadge (body: string) =
    match Cooklang.totalMinutes (Cooklang.parse body).Recipe with
    | None -> Html.none
    | Some minutes ->
        Html.span
            [ prop.className "text-sm text-gray-400 tabular-nums"
              prop.title "Total time, start to table"
              prop.text $" ({minutes}min)" ]

/// A recipe's title and how long it takes, as one run of text: the time sits
/// directly after the title and breaks to the next line with it.
///
/// `lg:contents` dissolves this again on a wide screen, where the title, the
/// time and everything after them are items of the row itself and there is
/// room for the lot on one line.
let private titleWithTime (recipe: Recipe) dispatch =
    Html.div
        [ prop.className "min-w-0 max-w-full lg:contents"
          prop.children
              [ linkWith "text-blue-600 underline hover:text-blue-800" dispatch [ "recipe"; recipe.id ] recipe.title
                timeBadge recipe.body ] ]

/// A recipe's tags, after its title: small grey rectangles, the same sharp
/// corners as everything else on the page.
let private tagBadges (tags: Tag list) =
    [ for tag in tags ->
          Html.span
              [ prop.key tag.id
                prop.className "bg-gray-100 px-1.5 py-0.5 text-xs text-gray-600"
                prop.text tag.name ] ]

/// The tags across the top of the recipe list: "All", then one per tag, the
/// one being filtered by filled in. Tapping a tag shows only the recipes
/// carrying it; tapping it again, or "All", shows the lot. Tags are made and
/// named on a recipe's Tags tab, so there is nothing to add here.
///
/// On a phone this shares its line with the "New Recipe" button, so it takes
/// the space left over and scrolls sideways through however many tags there
/// are. At md it goes back to a line of its own and wraps.
///
/// Each chip carries how many recipes it would show: `recipes` is every
/// recipe in the pantry and `links` which tags they carry.
let private tagFilterBar (tags: Tag list) (recipes: Recipe list) (links: RecipeTag list) (selected: string option) dispatch =
    match tags with
    | [] -> Html.none
    | tags ->
        let recipeIds = recipes |> List.map (fun r -> r.id) |> Set.ofList

        // Distinct recipes, so a tag added twice to one recipe counts it once.
        let counts =
            links
            |> List.filter (fun l -> recipeIds.Contains l.recipe_id)
            |> List.distinctBy (fun l -> l.tag_id, l.recipe_id)
            |> List.countBy (fun l -> l.tag_id)
            |> Map.ofList

        // One border on both states, so the selected one doesn't change height.
        let chip (label: string) (count: int) (isActive: bool) (msg: Msg) =
            Html.button
                [ prop.type' "button"
                  prop.className (
                      "flex shrink-0 items-center gap-1.5 border px-2 py-0.5 text-sm "
                      + if isActive then
                            "border-brand bg-brand font-semibold text-white"
                        else
                            "border-gray-300 text-gray-700 hover:bg-gray-50"
                  )
                  prop.ariaLabel $"{label}, {count} recipes"
                  prop.children
                      [ Html.span label
                        Html.span
                            [ prop.className (
                                  "min-w-5 rounded-full px-1.5 text-center text-xs font-medium tabular-nums "
                                  + if isActive then "bg-white/25 text-white" else "bg-gray-100 text-gray-500"
                              )
                              prop.text (string count) ] ]
                  prop.onClick (fun _ -> dispatch msg) ]

        Html.div
            [ prop.className
                  "no-scrollbar flex min-w-0 flex-1 items-center gap-2 overflow-x-auto lg:mb-3 lg:flex-wrap lg:overflow-visible"
              prop.children
                  [ chip "All" recipes.Length selected.IsNone (FilterByTag None)
                    for tag in Shared.Tag.sorted (fun (t: Tag) -> t.name) tags do
                        let isActive = (selected = Some tag.id)

                        chip
                            tag.name
                            (counts |> Map.tryFind tag.id |> Option.defaultValue 0)
                            isActive
                            (FilterByTag(if isActive then None else Some tag.id)) ] ]

/// "Sort: Recently added · Name ↑ · Cook time" - plain links, the current one
/// in bold with an arrow for which way round it is. Tapping it again turns it.
let private sortLinks (current: RecipeSort) (reversed: bool) dispatch =
    Html.div
        [ prop.className "mb-2 flex flex-wrap items-center gap-x-1 text-sm text-gray-500"
          prop.children
              [ Html.span [ prop.className "mr-1"; prop.text "Sort:" ]
                for i, (sort, label) in List.indexed [ RecentlyAdded, "Recently added"; ByName, "Name"; ByCookTime, "Cook time" ] do
                    if i > 0 then
                        Html.span [ prop.ariaHidden true; prop.text "·" ]

                    Html.button
                        [ prop.type' "button"
                          prop.className (
                              if sort = current then
                                  "font-semibold text-gray-900"
                              else
                                  "text-gray-500 underline-offset-2 hover:underline"
                          )
                          prop.ariaPressed ((sort = current))
                          prop.text (
                              if sort = current then
                                  // Newest first is the one that starts high.
                                  let descending = (sort = RecentlyAdded) <> reversed
                                  label + (if descending then " ↓" else " ↑")
                              else
                                  label
                          )
                          prop.onClick (fun _ -> dispatch (SortRecipes sort)) ] ] ]

let private listPage (model: Model) (known: CooklangEditor.KnownNames) dispatch =
    Html.div
        [ // On a phone the button and the tags share one line, pinned to the top
          // so the tags stay in reach however far down the list you have got. At
          // md the two stack again, as a bar of their own above the recipes.
          Html.div
              [ prop.className "pinned-bar mb-3 flex items-center gap-2 lg:mb-0 lg:block"
                prop.children
                    [ Html.button
                          [ prop.type' "button"
                            prop.className
                                "shrink-0 bg-brand px-3 py-1 font-semibold text-white hover:shadow-md hover:shadow-brand/30 lg:mb-3"
                            prop.text "New Recipe"
                            prop.onClick (fun _ -> dispatch OpenNewRecipe) ]
                      tagFilterBar model.Tags model.Recipes model.RecipeTags (activeTag model) dispatch ] ]
          if not model.Recipes.IsEmpty then
              sortLinks model.RecipeSort model.RecipeSortReversed dispatch
          match shownRecipes model with
          | [] when not model.Recipes.IsEmpty -> Html.p "No recipes with that tag."
          | [] -> Html.p "No recipes yet."
          | recipes ->
              Html.ul
                  [ prop.className "flex flex-col gap-1"
                    prop.children
                        [ for r in recipes ->
                              Html.li
                                  [ prop.key r.id
                                    // Wraps at md, so a recipe with a few tags on
                                    // it takes a second line instead of overflowing.
                                    prop.className "flex items-start gap-2 lg:flex-wrap lg:items-center"
                                    prop.children
                                        [ // Same box as the number on the menu page, so the
                                          // + here and the × there share a column.
                                          Html.button
                                              [ prop.type' "button"
                                                prop.className "icon-btn w-6 shrink-0 px-1 text-left text-gray-400 hover:text-red-600"
                                                prop.title "Delete recipe"
                                                prop.text "×"
                                                prop.onClick (fun _ -> dispatch (ConfirmDelete r.id)) ]
                                          Html.button
                                              [ prop.type' "button"
                                                prop.className "icon-btn -ml-2 px-1 text-gray-400 hover:text-green-700"
                                                prop.title "Add to menu"
                                                prop.text "+"
                                                prop.onClick (fun _ -> dispatch (AddToMenu r.id)) ]
                                          // Phones: who added it and the tags go under the
                                          // title, indented a little, so a long title and
                                          // its tags don't fight over the one line.
                                          // `contents` hands them all back to the row at md,
                                          // where each badge wraps on its own as it did
                                          // before.
                                          Html.div
                                              [ prop.className "flex min-w-0 flex-1 flex-col items-start gap-1 lg:contents"
                                                prop.children
                                                    [ titleWithTime r dispatch
                                                      noteSpan "text-sm text-gray-400" (addedByNote model r.user_id)
                                                      match tagsOf model r.id with
                                                      | [] -> Html.none
                                                      | tags ->
                                                          Html.div
                                                              [ prop.className "flex flex-wrap gap-2 pl-3 lg:contents"
                                                                prop.children (tagBadges tags) ] ] ] ] ] ] ]
          match model.NewRecipe with
          | Some recipe -> newRecipeModal recipe known dispatch
          | None -> Html.none ]

/// Shown when every ingredient of the recipe is already on the current list.
let private confirmShoppingAddModal (recipe: Recipe) dispatch =
    confirmModal
        "All the ingredients for this recipe are already in the current grocery list. Add them again?"
        "Add again"
        Primary
        CancelShoppingAdd
        (AddToShoppingListAnyway recipe.id)
        dispatch

let private quantityText (q: Cooklang.Quantity option) (unit: string option) =
    let amount =
        match q with
        | Some(Quantity.Number n) -> string n
        | Some(Quantity.Text t) -> t
        | None -> ""

    match amount, unit with
    | "", None -> ""
    | "", Some u -> u
    | a, None -> a
    | a, Some u -> $"{a} {u}"

/// One step's items as running text: ingredient and cookware names in bold,
/// with the amount after in grey; timers as their duration.
let private stepText (items: Cooklang.Item list) =
    [ for item in items do
          match item with
          | Cooklang.Item.Text t -> Html.text t
          | Cooklang.Item.Ingredient i ->
              Html.span [ prop.className "font-semibold"; prop.text i.Name ]

              match quantityText i.Quantity i.Unit with
              | "" -> ()
              | q -> Html.span [ prop.className "text-gray-500"; prop.text $" ({q})" ]
          | Cooklang.Item.Cookware c -> Html.span [ prop.className "font-semibold"; prop.text c.Name ]
          | Cooklang.Item.Timer t ->
              let duration = quantityText t.Quantity t.Unit
              Html.text (if duration = "" then defaultArg t.Name "" else duration) ]

/// The recipe as a numbered list of steps, with section headings and notes
/// where they fall. Numbering runs through the whole recipe.
let private stepsView (body: string) =
    let recipe = (Cooklang.parse body).Recipe
    let mutable n = 0

    Html.div
        [ prop.className "flex flex-col gap-3"
          prop.children
              [ if Cooklang.steps recipe |> List.isEmpty then
                    Html.p [ prop.className "text-sm text-gray-500"; prop.text "No steps yet. Write some on the Cooklang tab." ]
                for section in recipe.Sections do
                    match section.Name with
                    | Some name -> Html.h3 [ prop.className "font-semibold"; prop.text name ]
                    | None -> ()

                    for block in section.Blocks do
                        match block with
                        | Cooklang.Block.Step items ->
                            n <- n + 1

                            Html.div
                                [ prop.className "flex gap-2"
                                  prop.children
                                      [ Html.span [ prop.className "w-6 shrink-0 text-right text-gray-500 tabular-nums"; prop.text $"{n}." ]
                                        Html.p [ prop.className "min-w-0"; prop.children (stepText items) ] ] ]
                        | Cooklang.Block.Note note ->
                            Html.p [ prop.className "ml-8 text-sm text-gray-500 italic"; prop.text note ] ] ]

/// Tap or long press on a list row. One press is in flight at a time: from
/// pointer-down it is `Pending`; if the finger stays put for `holdMs` it
/// becomes `Held` and the row goes into editing; lifting before that is a
/// tap; moving (a scroll) or the browser cancelling it drops it.
module private Press =
    type State =
        | Idle
        | Pending of timer: float * x: float * y: float
        | Held

    /// How a press ended: lifted in time, lifted after the hold, or there
    /// was no press on (a lift after a scroll cancelled it, or in a field).
    type Ended =
        | Tap
        | LongPress
        | NoPress

    let private holdMs = 500
    let private slop = 10.0
    let mutable private state = Idle

    let cancel () =
        match state with
        | Pending(timer, _, _) -> window.clearTimeout timer
        | _ -> ()

        state <- Idle

    let start (e: Browser.Types.PointerEvent) (onHeld: unit -> unit) =
        cancel ()

        let timer =
            window.setTimeout (
                (fun () ->
                    state <- Held
                    onHeld ()),
                holdMs
            )

        state <- Pending(timer, e.clientX, e.clientY)

    let move (e: Browser.Types.PointerEvent) =
        match state with
        | Pending(_, x, y) when abs (e.clientX - x) > slop || abs (e.clientY - y) > slop -> cancel ()
        | _ -> ()

    /// What the press that just ended was, and puts things back to rest.
    let finish () =
        let ended = state
        cancel ()

        match ended with
        | Pending _ -> Tap
        | Held -> LongPress
        | Idle -> NoPress

/// Sliding a grocery row sideways, finger down. A drag that goes more
/// across than down is a swipe: it takes over from `Press` (no tap, no long
/// press) and moves the row under the finger; lifting past `openAt` leaves
/// it open on its options, anything short of that puts it back. Mostly-
/// vertical movement is left to the page, which is scrolling.
module private Swipe =
    /// The width of one option behind a row, which an open row sits that far
    /// to the left of; or of two.
    let width = 88.0
    let private openAt = 40.0
    let private slop = 10.0

    type private Drag =
        { X: float
          Y: float
          Width: float
          /// Where the row sat when the finger went down: 0, or `-Width` open.
          Base: float
          Row: obj
          mutable Swiping: bool
          mutable Offset: float }

    let mutable private drag: Drag option = None

    let start (e: Browser.Types.PointerEvent) (isOpen: bool) (options: int) =
        let width = width * float options

        drag <-
            Some
                { X = e.clientX
                  Y = e.clientY
                  Width = width
                  Base = (if isOpen then -width else 0.0)
                  Row = e.currentTarget
                  Swiping = false
                  Offset = if isOpen then -width else 0.0 }

    /// True once this press has become a swipe.
    let move (e: Browser.Types.PointerEvent) =
        match drag with
        | Some d ->
            let dx = e.clientX - d.X
            let dy = e.clientY - d.Y

            if not d.Swiping && abs dx > slop && abs dx > abs dy then
                d.Swiping <- true

            if d.Swiping then
                // Only leftwards, and not much past the options.
                d.Offset <- min 0.0 (max (-d.Width - width * 0.3) (d.Base + dx))
                d.Row?style?transition <- "none"
                // `translate`, not `transform`: it is what the row's classes set.
                d.Row?style?translate <- $"{d.Offset}px"

            d.Swiping
        | None -> false

    /// `Some open` if the press was a swipe (and so is spent), `None` if it
    /// wasn't. Hands the row back to its class, which says where it rests.
    let finish () =
        let ended = drag
        drag <- None

        match ended with
        | Some d ->
            d.Row?style?transition <- ""
            d.Row?style?translate <- ""
            if d.Swiping then Some(d.Offset < -openAt) else None
        | None -> None

let private detailTabs (current: DetailTab) dispatch =
    Html.div
        [ prop.className "flex shrink-0 gap-4 border-b border-gray-200"
          prop.role "tablist"
          prop.children
              [ for tab, label in [ RecipeTab, "Recipe"; CooklangTab, "Cooklang"; TagsTab, "Tags" ] ->
                    let selected = (tab = current)

                    Html.button
                        [ prop.type' "button"
                          prop.role "tab"
                          prop.ariaSelected selected
                          prop.className (
                              "-mb-px border-b-2 px-1 py-1 text-sm "
                              + if selected then "border-brand font-semibold text-ink" else "border-transparent text-gray-500 hover:text-ink"
                          )
                          prop.text label
                          prop.onClick (fun _ -> dispatch (SelectDetailTab tab)) ] ] ]

/// One row on a recipe's Tags tab. The box is whether this recipe has the
/// tag; the manners are a grocery row's - a tap anywhere on the row
/// puts the tag on or takes it off, a long press turns the name into a field
/// and renames the tag itself, everywhere it is used. The × deletes it for
/// good, so it has its own press.
let private tagRow (tag: Tag) (isOn: bool) (editing: string option) (onToggle: unit -> unit) dispatch =
    let field = $"tag-{tag.id}"

    Html.li
        [ prop.key tag.id
          prop.children
              [ Html.div
                    [ prop.className "press-row flex select-none items-center gap-2 py-1"
                      prop.onPointerDown (fun e ->
                          if editing.IsNone && e.button = 0 then
                              e.currentTarget?setPointerCapture (e.pointerId)
                              Press.start e (fun () -> dispatch (StartEditTag tag.id)))
                      prop.onPointerMove Press.move
                      prop.onPointerCancel (fun _ -> Press.cancel ())
                      prop.onPointerUp (fun _ ->
                          match Press.finish () with
                          | Press.Tap -> onToggle ()
                          // Focusing inside the pointer event is what raises
                          // the keyboard on iOS; from the timer it would not.
                          | Press.LongPress ->
                              match document.getElementById field with
                              | null -> ()
                              | el -> el.focus ()
                          | Press.NoPress -> ())
                      prop.onContextMenu (fun e -> e.preventDefault ())
                      prop.children
                          [ Html.input
                                [ prop.type' "checkbox"
                                  prop.className "pointer-events-none"
                                  prop.isChecked isOn
                                  prop.onChange (fun (_: bool) -> onToggle ()) ]
                            match editing with
                            // No form around the field: the whole detail page is
                            // one, and Enter there would save the recipe.
                            | Some draft ->
                                Html.input
                                    [ prop.id field
                                      prop.className "min-w-0 flex-1 select-text bg-transparent py-0.5 outline-none"
                                      prop.type' "text"
                                      prop.ariaLabel "Rename tag"
                                      prop.autoComplete "off"
                                      prop.custom ("enterKeyHint", "done")
                                      prop.value draft
                                      prop.onChange (EditTagChanged >> dispatch)
                                      prop.onKeyDown (fun e ->
                                          if e.key = "Enter" then
                                              e.preventDefault ()
                                              dispatch SaveEditTag
                                          elif e.key = "Escape" then
                                              dispatch CancelEditTag)
                                      prop.onBlur (fun _ -> dispatch SaveEditTag) ]
                            | None ->
                                // The × follows the name, as it does under a
                                // menu entry's sides, rather than floating off
                                // at the right edge of the row.
                                Html.span [ prop.className "min-w-0 truncate"; prop.text tag.name ]
                                Html.button
                                    [ prop.type' "button"
                                      prop.className "icon-btn px-1 text-gray-400 hover:text-red-600"
                                      prop.title "Delete tag"
                                      prop.text "×"
                                      // Keeps the row's press out of it, so this
                                      // is a tap on the × and nothing else.
                                      prop.onPointerDown (fun e -> e.stopPropagation ())
                                      prop.onClick (fun _ -> dispatch (ConfirmTagDelete tag.id)) ] ] ] ] ]

/// The blank row under the tags. Same manners as the grocery list's (Enter
/// adds and leaves the field ready for the next one; tapping away adds too),
/// again without a form of its own.
let private newTagRow (recipeId: string) (text: string) dispatch =
    Html.li
        [ // Keyed, like the rows above it, so adding keeps this input focused.
          prop.key "new"
          prop.className "flex items-center gap-2 py-1"
          prop.children
              [ // Lines the text up with the boxes above without being one.
                Html.input [ prop.type' "checkbox"; prop.disabled true; prop.ariaHidden true; prop.tabIndex -1 ]
                Html.input
                    [ prop.className "min-w-0 flex-1 bg-transparent py-0.5 outline-none placeholder:text-gray-400"
                      prop.type' "text"
                      prop.placeholder "Add a tag"
                      prop.ariaLabel "Add a tag"
                      prop.autoComplete "off"
                      prop.custom ("enterKeyHint", "done")
                      prop.value text
                      prop.onChange (NewTagChanged >> dispatch)
                      prop.onKeyDown (fun e ->
                          if e.key = "Enter" then
                              e.preventDefault ()
                              dispatch (AddTag recipeId))
                      prop.onBlur (fun _ -> dispatch (AddTag recipeId)) ] ] ]

/// A recipe's Tags tab: every tag the user has, ticked where this recipe has
/// it, and a blank row that makes a new one. Tags live nowhere else, so this
/// is also where they are renamed and deleted.
let private tagsTab (model: Model) (recipeId: string) dispatch =
    let on =
        model.RecipeTags
        |> List.filter (fun l -> l.recipe_id = recipeId)
        |> List.map (fun l -> l.tag_id)
        |> Set.ofList

    let editing (tag: Tag) =
        match model.EditingTag with
        | Some(id, draft) when id = tag.id -> Some draft
        | _ -> None

    Html.div
        [ Html.ul
              [ prop.className "flex flex-col gap-1"
                prop.children
                    [ for tag in Shared.Tag.sorted (fun (t: Tag) -> t.name) model.Tags do
                          tagRow tag (on.Contains tag.id) (editing tag) (fun () -> dispatch (ToggleTag(recipeId, tag.id))) dispatch
                      newTagRow recipeId model.NewTag dispatch ] ]
          // The long press is the only way to a rename, and unlike the
          // grocery list this tab is where tags are looked after.
          Html.p
              [ prop.className "mt-3 text-sm text-gray-500"
                prop.text "Tap a tag to put it on this recipe. Long press one to rename it." ] ]

let private aisleBadge (isDone: bool) (aisle: string) =
    Html.span
        [ prop.className (
              "shrink-0 bg-gray-100 px-1.5 py-0.5 text-sm tabular-nums "
              + (if isDone then "text-gray-300" else "text-gray-600")
          )
          prop.title $"Aisle {aisle}"
          prop.ariaLabel $"Aisle {aisle}"
          prop.text aisle ]

/// The aisle as a button that turns into a field for correcting it. Enter or
/// tapping away saves, Escape doesn't, and emptying it goes back to what was
/// looked up. `shown` is what to tap, `None` for nothing. Not a form: a
/// recipe's page is one already.
let private aisleEditor (model: Model) (row: string) (item: string) (aisle: string) (shown: ReactElement option) dispatch =
    match model.EditingAisle, shown with
    | Some(editing, draft), _ when editing = row ->
        Html.input
            [ prop.className "w-20 shrink-0 select-text border border-gray-400 px-1.5 text-right uppercase tabular-nums outline-none focus:border-gray-900"
              prop.type' "text"
              prop.ariaLabel $"Aisle for {item}"
              prop.placeholder "A12"
              prop.maxLength 20
              prop.autoComplete "off"
              prop.autoCapitalize.characters
              prop.custom ("spellCheck", false)
              prop.custom ("enterKeyHint", "done")
              prop.autoFocus true
              prop.value draft
              prop.onFocus (fun e -> (e.target :?> Browser.Types.HTMLInputElement).select ())
              prop.onPointerDown (fun e -> e.stopPropagation ())
              prop.onChange (EditAisleChanged >> dispatch)
              prop.onKeyDown (fun e ->
                  if e.key = "Enter" then
                      e.preventDefault ()
                      dispatch (SaveEditAisle item)
                  elif e.key = "Escape" then
                      dispatch CancelEditAisle)
              prop.onBlur (fun _ -> dispatch (SaveEditAisle item)) ]
    | _, Some shown ->
        Html.button
            [ prop.type' "button"
              prop.className "flex shrink-0"
              prop.ariaLabel (if aisle = "" then $"Set the aisle for {item}" else $"Change aisle {aisle} for {item}")
              // Its own press, not the start of one on the row.
              prop.onPointerDown (fun e -> e.stopPropagation ())
              prop.onClick (fun _ -> dispatch (StartEditAisle(row, aisle)))
              prop.children [ shown ] ]
    | _, None -> Html.none

/// Under a recipe's steps, for a pantry with a home Walmart: each ingredient's
/// aisle, or that it has none, or that nobody has looked; and a button to look
/// for the ones without.
let private recipeAisles (model: Model) (body: string) dispatch =
    match currentPantry model with
    | Some pantry when pantry.walmart_store <> "" ->
        let aisles = homeAisles model

        let ingredients =
            Cooklang.ingredients (Cooklang.parse body).Recipe
            |> List.map (fun i -> i.Name)
            |> List.filter (fun name -> Shared.Aisle.key name <> "")
            |> List.distinctBy Shared.Aisle.key
            |> List.map (fun name -> name, aisles |> Map.tryFind (Shared.Aisle.key name))

        let lookupOf (name: string) =
            model.AisleLookups |> Map.tryFind (pantry.walmart_store, Shared.Aisle.key name)

        let looking = ingredients |> List.filter (fun (name, _) -> lookupOf name = Some Looking)

        let missing =
            ingredients |> List.filter (fun (_, aisle) -> Option.defaultValue "" aisle = "") |> List.map fst

        if ingredients.IsEmpty then
            Html.none
        else
            Html.section
                [ // Room at the end to scroll the last one clear of the menu button.
                  prop.className "mt-6 max-w-sm pb-16 lg:pb-0"
                  prop.children
                      [ Html.div
                            [ prop.className "mb-1 flex items-center justify-between gap-3"
                              prop.children
                                  [ Html.h3 [ prop.className "font-semibold"; prop.text "Aisles" ]
                                    if not missing.IsEmpty then
                                        Html.button
                                            [ prop.type' "button"
                                              prop.className "border border-gray-300 px-3 py-1 text-sm text-gray-700 hover:bg-gray-50 disabled:text-gray-400"
                                              prop.disabled (not looking.IsEmpty)
                                              prop.text (
                                                  if not looking.IsEmpty then
                                                      $"Looking ({looking.Length} left)"
                                                  elif ingredients |> List.forall (snd >> Option.isNone) then
                                                      "Look up aisles"
                                                  else
                                                      "Retry missing"
                                              )
                                              prop.onClick (fun _ -> dispatch (LookUpAisles(pantry, missing))) ] ] ]
                        Html.p [ prop.className "mb-1 text-sm text-gray-500"; prop.text "Tap an aisle to correct it." ]
                        Html.ul
                            [ for name, aisle in ingredients ->
                                  Html.li
                                      [ prop.key name
                                        prop.className "flex items-center justify-between gap-3 py-0.5"
                                        prop.children
                                            [ Html.span [ prop.className "min-w-0 truncate"; prop.text name ]
                                              let edit aisle shown = aisleEditor model name name aisle (Some shown) dispatch

                                              let none (why: string) =
                                                  edit
                                                      ""
                                                      (Html.span
                                                          [ prop.className "text-sm text-gray-400"
                                                            prop.children
                                                                [ Html.text $"{why} "
                                                                  Html.span [ prop.className "text-gray-600 underline"; prop.text "Set" ] ] ])

                                              match aisle, lookupOf name with
                                              | Some aisle, _ when aisle <> "" -> edit aisle (aisleBadge false aisle)
                                              | _, Some Looking ->
                                                  Html.span
                                                      [ prop.className "spinner my-0.5 shrink-0"
                                                        prop.role "status"
                                                        prop.ariaLabel $"Looking for {name}" ]
                                              | _, Some(Looked answer) -> none answer.Why
                                              | None, None -> none "not looked up"
                                              | Some _, None -> none "no aisle found" ] ] ] ] ]
    | _ -> Html.none

let private detailPage (model: Model) (id: string) (known: CooklangEditor.KnownNames) dispatch =
    match findRecipe id model.Recipes, model.Edit with
    | Some _, Some edit ->
        let field = "w-full rounded border border-gray-300 px-2 py-1"

        // Phones: the form is the whole viewport, three rows - back + title,
        // the editor taking every remaining pixel (CodeMirror scrolls inside
        // it), and the actions. Desktop: the same rows in normal flow.
        Html.form
            [ prop.className "fixed inset-0 flex flex-col gap-3 p-4 pt-safe-4 pb-safe-4 lg:static lg:max-w-2xl lg:p-0"
              prop.onSubmit (fun e ->
                  e.preventDefault ()
                  dispatch (SaveRecipe id))
              prop.children
                  [ Html.div
                        [ prop.className "flex shrink-0 items-center gap-3"
                          prop.children
                              [ linkWith "shrink-0 whitespace-nowrap text-sm text-blue-600 hover:text-blue-800" dispatch [] "← All recipes"
                                Html.input
                                    [ prop.className (field + " min-w-0 text-lg font-semibold")
                                      prop.type' "text"
                                      prop.placeholder "Title"
                                      prop.value edit.Title
                                      prop.onChange (EditTitleChanged >> dispatch) ] ] ]
                    Html.div
                        [ prop.className "flex shrink-0 flex-wrap items-center gap-2"
                          prop.children
                              [ Html.button
                                    [ prop.type' "submit"
                                      prop.className "bg-blue-600 px-3 py-1 text-white hover:bg-blue-700"
                                      prop.text "Save" ]
                                Html.button
                                    [ prop.type' "button"
                                      prop.className "border border-gray-300 px-3 py-1 text-gray-700 hover:bg-gray-50"
                                      prop.onClick (fun _ -> dispatch (AddToShoppingList id))
                                      // Shorter on phones so the row stays on one line.
                                      prop.children
                                          [ Html.span [ prop.className "lg:hidden"; prop.text "Add to list" ]
                                            Html.span [ prop.className "hidden lg:inline"; prop.text "Add to groceries" ] ] ]
                                Html.button
                                    [ prop.type' "button"
                                      prop.className "ml-auto border border-red-300 px-3 py-1 text-red-600 hover:bg-red-50"
                                      prop.text "Delete"
                                      prop.onClick (fun _ -> dispatch (ConfirmDelete id)) ] ] ]
                    detailTabs model.DetailTab dispatch
                    // Both tabs stay mounted (the editor keeps its cursor and
                    // undo history); the one not selected is hidden.
                    Html.div
                        [ prop.className (
                              "min-h-0 flex-1 overflow-y-auto"
                              + if model.DetailTab = RecipeTab then "" else " hidden"
                          )
                          prop.children [ stepsView edit.Body; recipeAisles model edit.Body dispatch ] ]
                    // On desktop the form is in normal flow, so flex-1 is inert
                    // and the editor falls back to its own min-height.
                    Html.div
                        [ prop.className (
                              "min-h-0 flex-1 flex-col [&>div]:min-h-0 [&>div]:flex-1 [&_.cm-editor]:h-full"
                              + if model.DetailTab = CooklangTab then " flex" else " hidden"
                          )
                          prop.children
                              [ CooklangEditor.CooklangEditor(edit.Body, known, "Recipe", EditBodyChanged >> dispatch) ] ]
                    Html.div
                        [ prop.className (
                              "min-h-0 flex-1 overflow-y-auto"
                              + if model.DetailTab = TagsTab then "" else " hidden"
                          )
                          prop.children [ tagsTab model id dispatch ] ] ] ]
    | _ ->
        Html.div
            [ Html.p "Recipe not found (it may still be syncing, or it was deleted)."
              link dispatch [] "Back to recipes" ]

/// The blank row at the end of the list. Enter (the keyboard's "done" on
/// phones) adds the item and leaves the field focused for the next one;
/// tapping away adds it too. Either way the row is blank again afterwards.
let private newItemRow (text: string) dispatch =
    Html.li
        [ // Keyed, like the item rows, so adding keeps this input mounted and focused.
          prop.key "new"
          prop.children
              [ Html.form
                    [ prop.className "flex items-center gap-2 py-1"
                      prop.onSubmit (fun e ->
                          e.preventDefault ()
                          dispatch AddNewItem)
                      prop.children
                          [ // Lines the text up with the checkboxes above without being one.
                            Html.input [ prop.type' "checkbox"; prop.disabled true; prop.ariaHidden true; prop.tabIndex -1 ]
                            Html.input
                                [ prop.className "min-w-0 flex-1 bg-transparent py-0.5 outline-none placeholder:text-gray-400"
                                  prop.type' "text"
                                  prop.placeholder "Add an item"
                                  prop.ariaLabel "Add an item"
                                  prop.autoComplete "off"
                                  prop.custom ("enterKeyHint", "done")
                                  prop.value text
                                  prop.onChange (NewItemChanged >> dispatch)
                                  prop.onBlur (fun _ -> dispatch AddNewItem) ] ] ] ] ]

/// "Created: 3 days ago", from a row's ISO timestamp.
let private createdAge (createdAt: string) =
    "Created: " + Shared.Created.age DateTime.Now ((DateTime.Parse createdAt).ToLocalTime())

/// An aisle's heading, over the items in it. The box is for being done with
/// the aisle: it crosses the heading out and shuts it, and checks nothing
/// off. A tap anywhere else only shuts or opens it.
let private aisleHeading (name: string) (itemIds: string list) (folded: bool) (crossed: bool) dispatch =
    Html.div
        [ prop.className "flex items-center gap-2 border-b border-gray-200 py-1"
          prop.children
              [ Html.input
                    [ prop.type' "checkbox"
                      prop.ariaLabel $"Done with {name}"
                      prop.isChecked crossed
                      prop.onChange (fun (on: bool) -> dispatch (CrossAisle(itemIds, on))) ]
                Html.button
                    [ prop.type' "button"
                      prop.className "flex min-w-0 flex-1 items-center justify-between text-left text-sm font-semibold"
                      prop.ariaExpanded (not folded)
                      prop.onClick (fun _ -> dispatch (FoldAisle(itemIds, not folded)))
                      prop.children
                          [ Html.span
                                [ prop.className (if crossed then "text-gray-400 line-through" else "text-gray-600")
                                  prop.text $"{name} ({itemIds.Length})" ]
                            Html.span [ prop.className "px-1 text-gray-400"; prop.ariaHidden true; prop.text (if folded then "▸" else "▾") ] ] ] ] ]

/// How a grocery row is behaving: the usual (tap checks, long press
/// edits, swipe left shows its option), or picking rows for a group, when a
/// tap picks it instead and nothing else does anything.
type private RowMode =
    | Normal of swiped: bool
    | Picking of picked: bool

/// A grocery row: a tap anywhere on it (text or box) checks it, a
/// long press turns the text into a field for editing it. The box is only
/// drawn for the pointer - the row handles the gesture - but still takes
/// the keyboard. `editing` is the text typed so far while editing. `note`
/// is where the item came from, "(Added by Joe, from Focaccia)", shown beside
/// the text and left out of it: editing changes the item, never where it came
/// from. On a phone it drops to a second line of its own instead.
///
/// `aisle` is where the home store keeps it, at the right edge. `onAisle`
/// corrects that, from beside "Group", which is the way to it for a row that
/// shows no aisle; `None` without a home store.
///
/// `grouped` is what a group stands for: the items merged into it, each as
/// its text and the recipes it came from, drawn as a small tree under it. A
/// group swipes to "Ungroup" rather than "Group", and can't itself be picked.
let private itemRow
    (id: string)
    (text: string)
    (note: string)
    (aisle: ReactElement)
    (onAisle: (unit -> unit) option)
    (isDone: bool)
    (editing: string option)
    (mode: RowMode)
    (grouped: (string * string) list)
    (onDone: bool -> unit)
    dispatch
    =
    let field = $"edit-{id}"
    let isGroup = not grouped.IsEmpty
    let pickable = not isDone && not isGroup

    let swiped =
        match mode with
        | Normal swiped -> swiped
        | Picking _ -> false

    let picked =
        match mode with
        | Picking picked -> picked
        | Normal _ -> false

    Html.li
        [ prop.key id
          prop.children
              [ Html.div
                  [ prop.className "relative overflow-hidden"
                    prop.children
                      [ // Behind the row, uncovered as it slides left.
                        match mode with
                        | Normal _ ->
                            match onAisle with
                            | Some onAisle ->
                                Html.button
                                    [ prop.type' "button"
                                      prop.className "absolute inset-y-0 right-22 flex w-22 items-center justify-center bg-gray-600 text-sm font-medium text-white"
                                      prop.tabIndex (if swiped then 0 else -1)
                                      prop.ariaHidden (not swiped)
                                      prop.text "Aisle"
                                      prop.onClick (fun _ -> onAisle ()) ]
                            | None -> Html.none

                            Html.button
                                [ prop.type' "button"
                                  // w-22 is `Swipe.width`.
                                  prop.className "absolute inset-y-0 right-0 flex w-22 items-center justify-center bg-gray-800 text-sm font-medium text-white"
                                  prop.tabIndex (if swiped then 0 else -1)
                                  prop.ariaHidden (not swiped)
                                  prop.text (if isGroup then "Ungroup" else "Group")
                                  prop.onClick (fun _ -> dispatch (if isGroup then Ungroup id else StartGrouping id)) ]
                        | Picking _ -> Html.none
                        Html.div
                            [ prop.className (
                                  "swipe-row relative flex select-none items-center gap-2 py-1 transition-[translate] duration-200"
                                  + (if picked then " bg-gray-100" else " bg-white")
                                  // Where it rests; a drag moves it inline and hands back to this.
                                  + (if not swiped then " translate-x-0"
                                     elif onAisle.IsSome then " -translate-x-44"
                                     else " -translate-x-22")
                              )
                              prop.onPointerDown (fun e ->
                                  if editing.IsNone && e.button = 0 then
                                      // Capture, so the rest of the press reaches this row
                                      // even once the span under the finger has become the field.
                                      e.currentTarget?setPointerCapture (e.pointerId)

                                      match mode with
                                      | Normal swiped ->
                                          Swipe.start e swiped (if onAisle.IsSome then 2 else 1)
                                          Press.start e (fun () -> dispatch (StartEditItem id))
                                      | Picking _ -> Press.start e ignore)
                              prop.onPointerMove (fun e -> if Swipe.move e then Press.cancel () else Press.move e)
                              prop.onPointerCancel (fun _ ->
                                  Swipe.finish () |> ignore
                                  Press.cancel ())
                              prop.onPointerUp (fun _ ->
                                  match Swipe.finish () with
                                  | Some isOpen ->
                                      Press.cancel ()
                                      dispatch (SwipeItem(if isOpen then Some id else None))
                                  | None ->
                                      match mode, Press.finish () with
                                      | Picking _, (Press.Tap | Press.LongPress) -> if pickable then dispatch (ToggleGroupItem id)
                                      | Picking _, Press.NoPress -> ()
                                      // A tap on an open row closes it rather than checking it.
                                      | Normal true, Press.Tap -> dispatch (SwipeItem None)
                                      | Normal _, Press.Tap -> onDone (not isDone)
                                      // The field is on screen by now. Focusing it here, inside
                                      // the pointer event, is what makes iOS raise the keyboard;
                                      // from the timer it would not.
                                      | Normal _, Press.LongPress ->
                                          match document.getElementById field with
                                          | null -> ()
                                          | el -> el.focus ()
                                      | Normal _, Press.NoPress -> ())
                              // Android's long-press menu, and the right-click one on desktop.
                              prop.onContextMenu (fun e -> e.preventDefault ())
                              prop.children
                                  [ Html.input
                                        [ prop.type' "checkbox"
                                          prop.className "pointer-events-none"
                                          prop.isChecked (
                                              match mode with
                                              | Picking picked -> picked
                                              | Normal _ -> isDone
                                          )
                                          // Only what is still to buy can be grouped.
                                          prop.disabled (
                                              match mode with
                                              | Picking _ -> not pickable
                                              | Normal _ -> false
                                          )
                                          prop.onChange (fun (isChecked: bool) ->
                                              match mode with
                                              | Picking _ -> if pickable then dispatch (ToggleGroupItem id)
                                              | Normal _ -> onDone isChecked) ]
                                    match editing with
                                    | Some draft ->
                                        Html.form
                                            [ prop.className "flex min-w-0 flex-1"
                                              prop.onSubmit (fun e ->
                                                  e.preventDefault ()
                                                  dispatch SaveEditItem)
                                              prop.children
                                                  [ Html.input
                                                        [ prop.id field
                                                          prop.className "min-w-0 flex-1 select-text bg-transparent py-0.5 outline-none"
                                                          prop.type' "text"
                                                          prop.ariaLabel "Edit item"
                                                          prop.autoComplete "off"
                                                          prop.custom ("enterKeyHint", "done")
                                                          prop.value draft
                                                          prop.onChange (EditItemChanged >> dispatch)
                                                          prop.onKeyDown (fun e -> if e.key = "Escape" then dispatch CancelEditItem)
                                                          prop.onBlur (fun _ -> dispatch SaveEditItem) ] ] ]
                                    | None ->
                                        // Phones: who added it and the recipes it comes from
                                        // go under the item, indented a little, so a long
                                        // note doesn't push the item itself into wrapping.
                                        // Desktop has room for one line.
                                        Html.div
                                            [ prop.className "flex min-w-0 flex-1 flex-col lg:flex-row lg:items-center lg:gap-2"
                                              prop.children
                                                  [ Html.span
                                                        [ prop.className (if isDone then "text-gray-400 line-through" else "")
                                                          prop.text text ]

                                                    noteSpan
                                                        ("text-sm " + (if isDone then "text-gray-300" else "text-gray-400"))
                                                        note ] ]

                                        aisle ] ] ] ]
                // What the group stands for, one line each, hung off a rule
                // that drops from under the checkbox.
                if isGroup then
                    Html.ul
                        [ prop.className "mb-1 ml-1.5 border-l-2 border-gray-200 pl-5"
                          prop.children
                              [ for childText, childNote in grouped ->
                                    Html.li
                                        [ prop.className (
                                              "py-0.5 text-sm "
                                              + (if isDone then "text-gray-300" else "text-gray-600")
                                          )
                                          prop.children
                                              [ Html.span [ prop.text childText ]
                                                if childNote <> "" then
                                                    Html.span
                                                        [ prop.className (
                                                              "ml-1 " + (if isDone then "text-gray-300" else "text-gray-400")
                                                          )
                                                          prop.text childNote ] ] ] ] ] ] ]

/// The bar along the bottom while rows are being picked for a group: the
/// name the group will have, the button that makes it, and × to stop.
let private groupingBar (g: Grouping) dispatch =
    let ready = canGroup g

    Html.form
        [ prop.className "fixed inset-x-4 bottom-safe-4 z-[60] mx-auto flex max-w-md items-center gap-2 rounded-full bg-white py-1.5 pr-1.5 pl-2 shadow-lg shadow-black/15"
          prop.onSubmit (fun e ->
              e.preventDefault ()
              if ready then dispatch ConfirmGrouping)
          prop.children
              [ Html.button
                    [ prop.type' "button"
                      prop.className "flex h-8 w-8 shrink-0 items-center justify-center rounded-full text-lg text-gray-500 hover:bg-gray-100"
                      prop.ariaLabel "Stop grouping"
                      prop.text "×"
                      prop.onClick (fun _ -> dispatch CancelGrouping) ]
                Html.input
                    [ prop.className "min-w-0 flex-1 bg-transparent py-1 outline-none"
                      prop.type' "text"
                      prop.ariaLabel "Group name"
                      prop.placeholder "Group name"
                      prop.autoComplete "off"
                      prop.custom ("enterKeyHint", "done")
                      prop.value g.Name
                      prop.onChange (GroupNameChanged >> dispatch) ]
                Html.button
                    [ prop.type' "submit"
                      prop.className (
                          "shrink-0 rounded-full px-4 py-1.5 text-sm font-medium "
                          + (if ready then "bg-gray-900 text-white" else "bg-gray-200 text-gray-400")
                      )
                      prop.disabled (not ready)
                      prop.title (
                          if g.Selected.IsEmpty then "Pick the items to group"
                          elif ready then ""
                          else "Give the group a new name"
                      )
                      prop.text (
                          match g.Selected.Length with
                          | 0
                          | 1 -> "Group"
                          | n -> $"Group {n}"
                      ) ] ] ]

let private groceriesPage (model: Model) dispatch =
    let list = currentList model

    let items =
        match list with
        | Some list -> model.ShoppingItems |> List.filter (fun i -> i.list_id = list.id)
        | None -> []

    // Unchecked items, then the blank row, then the menu's sides, then what's
    // already checked: everything still to buy stays above the ticked-off tail.
    // Items grouped into another are drawn under it rather than as items of
    // their own. One whose group isn't here (not synced yet, or gone) stays
    // an item, so nothing on the list can go missing.
    let ids = items |> List.map (fun i -> i.id) |> Set.ofList
    let underGroup (i: ShoppingItem) = i.group_id <> "" && ids.Contains i.group_id
    let grouped, items = items |> List.partition underGroup
    let groupOf = grouped |> List.groupBy (fun i -> i.group_id) |> Map.ofList

    let todo, ``done`` = items |> List.partition (fun i -> i.``done`` = 0)

    let aisles = homeAisles model

    let aisleOf (item: ShoppingItem) =
        aisles |> Map.tryFind (Shared.Aisle.key item.name) |> Option.defaultValue ""

    // Nothing to group by until something has an aisle.
    let canGroupByAisle = items |> List.exists (fun i -> aisleOf i <> "")
    let byAisle = canGroupByAisle && model.AisleView.Grouped

    // Every recipe with the ingredients its Cooklang names, newest first: what
    // an item's "from Focaccia" is read off, freshly on every render, so
    // editing a recipe moves the labels with it. Who added the item is stored
    // on it, so that half of the note stands still.
    let recipeIngredients =
        model.Recipes
        |> List.map (fun r -> r.title, ingredientsOf r |> List.map (fun i -> i.Name))

    let row (item: ShoppingItem) =
        let editing =
            match model.EditingItem with
            | Some(id, draft) when id = item.id -> Some draft
            | _ -> None

        itemRow
            item.id
            (Shared.ShoppingItem.text item.quantity item.unit item.name)
            (Shared.Note.text
                [ Shared.Note.addedBy (whoAdded model item.user_id)
                  Shared.Note.from (Shared.ShoppingItem.sources recipeIngredients item.name) ])
            (let aisle = aisleOf item
             let isDone = item.``done`` <> 0

             // The heading says it, when there are headings.
             if aisle = "" || (byAisle && not isDone) then
                 aisleEditor model item.id item.name aisle None dispatch
             elif model.Grouping.IsSome then
                 aisleBadge isDone aisle
             else
                 aisleEditor model item.id item.name aisle (Some(aisleBadge isDone aisle)) dispatch)
            (match currentPantry model with
             | Some pantry when pantry.walmart_store <> "" ->
                 Some(fun () -> dispatch (StartEditAisle(item.id, aisleOf item)))
             | _ -> None)
            (item.``done`` <> 0)
            editing
            (match model.Grouping with
             | Some g -> Picking(List.contains item.id g.Selected)
             | None -> Normal(model.SwipedItem = Some item.id))
            (groupOf
             |> Map.tryFind item.id
             |> Option.defaultValue []
             |> List.map (fun child ->
                 Shared.ShoppingItem.text child.quantity child.unit child.name,
                 Shared.Note.text [ Shared.Note.from (Shared.ShoppingItem.sources recipeIngredients child.name) ]))
            (fun isDone -> dispatch (SetShoppingItemDone(item.id, isDone)))
            dispatch

    Html.div
        [ match list with
          | Some list ->
              match model.Grouping with
              // Over the menu button too: × is the way out while it is up.
              | Some g -> groupingBar g dispatch
              | None ->
                  // Bottom-left, on the same line as the menu button bottom-right;
                  // the same white pill, since it floats over the list.
                  Html.p
                      [ prop.className "fixed bottom-safe-4 left-4 z-50 flex h-9 items-center rounded-full bg-white px-3 text-sm text-gray-500 shadow-lg shadow-black/15"
                        prop.text (createdAge list.created_at) ]
              Html.div
                  [ // Phones: name left, button at the right edge. Desktop: both on the left.
                    prop.className "mb-3 flex items-center justify-between gap-3 lg:justify-start"
                    prop.children
                        [ Html.h2 [ prop.className "min-w-0 truncate text-lg font-semibold"; prop.title list.name; prop.text list.name ]
                          Html.button
                              [ prop.type' "button"
                                prop.className "border border-gray-300 px-3 py-1 text-gray-700 hover:bg-gray-50"
                                prop.text "Archive"
                                prop.onClick (fun _ -> dispatch (ConfirmArchive CurrentShoppingList)) ] ] ]
          | None ->
              Html.p
                  [ prop.className "mb-3 text-gray-500"
                    prop.text "Nothing on the list yet. Add ingredients from a recipe page, or type an item below." ]
          if canGroupByAisle then
              Html.label
                  [ prop.className "mb-2 flex w-fit cursor-pointer select-none items-center gap-2 text-sm text-gray-500"
                    prop.children
                        [ Html.input
                              [ prop.type' "checkbox"
                                prop.isChecked byAisle
                                prop.onChange (fun (_: bool) -> dispatch ToggleGroupByAisle) ]
                          Html.span "Group by aisle" ] ]
          if byAisle then
              // In the order a walk through the store meets them, then
              // whatever has no aisle.
              for aisle, items in todo |> List.groupBy aisleOf |> List.sortBy (fst >> Shared.Aisle.order) do
                  let ids = items |> List.map (fun i -> i.id)
                  let all (set: Set<string>) = ids |> List.forall set.Contains
                  let folded = all model.AisleView.Folded

                  Html.section
                      [ prop.key ("aisle " + aisle)
                        prop.className "mb-2"
                        prop.children
                            [ aisleHeading
                                  (if aisle = "" then "No aisle" else $"Aisle {aisle}")
                                  ids
                                  folded
                                  (all model.AisleView.Crossed)
                                  dispatch
                              if not folded then
                                  Html.ul [ prop.className "flex flex-col gap-1"; prop.children (List.map row items) ] ] ]
          Html.ul
              [ prop.key "list"
                prop.className "flex flex-col gap-1"
                prop.children
                    [ if not byAisle then
                          yield! List.map row todo
                      newItemRow model.NewItem dispatch ] ]
          // Sides noted on the current menu, checkable here like the items
          // above. They live with the menu and are archived with it.
          match sideGroups (currentMenuSides model) with
          | [] -> Html.none
          | groups ->
              Html.h3 [ prop.className "mt-4 mb-1 text-sm font-semibold text-gray-500"; prop.text "Menu sides" ]
              Html.ul
                  [ prop.className "flex flex-col gap-1"
                    prop.children
                        [ for g in groups do
                              Html.li
                                  [ Html.label
                                        [ prop.className "flex cursor-pointer select-none items-center gap-2 py-1"
                                          prop.children
                                              [ Html.input
                                                    [ prop.type' "checkbox"
                                                      prop.isChecked g.Done
                                                      prop.onChange (fun (isChecked: bool) ->
                                                          dispatch (SetSidesDone(g.Ids, isChecked))) ]
                                                Html.span
                                                    [ prop.className (if g.Done then "text-gray-400 line-through" else "")
                                                      prop.text (
                                                          match g.Ids.Length with
                                                          | 1 -> g.Name
                                                          | n -> $"{n} × {g.Name}"
                                                      ) ] ] ] ] ] ]
          // The ticked-off tail, last. `mt-1` stands in for the gap it used to
          // sit in when it was part of the list above.
          match ``done`` with
          | [] -> Html.none
          | items -> Html.ul [ prop.className "mt-1 flex flex-col gap-1"; prop.children (List.map row items) ] ]

// ---------------------------------------------------------------------------
// Shopping list: links to things to buy
// ---------------------------------------------------------------------------

let private confirmPurchaseRemoveModal (purchase: Purchase) dispatch =
    confirmModal
        $"Remove \"{Shared.Purchase.label purchase.name purchase.url}\" from the shopping list?"
        "Remove"
        Danger
        CancelPurchaseRemove
        (RemovePurchase purchase.id)
        dispatch

/// The blank row at the end: paste a link, Enter adds it, and so does tapping
/// away. The server works out what it is a link to.
let private newPurchaseRow (text: string) dispatch =
    Html.li
        [ prop.key "new"
          prop.children
              [ Html.form
                    [ prop.className "flex items-center gap-2 py-1"
                      prop.onSubmit (fun e ->
                          e.preventDefault ()
                          dispatch AddPurchase)
                      prop.children
                          [ Html.input [ prop.type' "checkbox"; prop.disabled true; prop.ariaHidden true; prop.tabIndex -1 ]
                            Html.input
                                [ prop.className "min-w-0 flex-1 bg-transparent py-0.5 outline-none placeholder:text-gray-400"
                                  // Not `url`: the browser would refuse the sentence a shop's
                                  // share button puts round its link, which `link` reads fine.
                                  prop.type' "text"
                                  prop.placeholder "Paste an Amazon, Walmart or other link"
                                  prop.ariaLabel "Paste an Amazon or product link"
                                  prop.autoComplete "off"
                                  prop.autoCapitalize.off
                                  prop.custom ("inputMode", "url")
                                  prop.custom ("enterKeyHint", "done")
                                  prop.value text
                                  prop.onChange (NewPurchaseChanged >> dispatch)
                                  prop.onBlur (fun _ -> dispatch AddPurchase) ] ] ] ] ]

/// A purchase with its name and price open for typing over: for the shop
/// that wouldn't say, or a name longer than anyone needs. "Look up" asks the
/// shop again.
let private purchaseEditRow (purchase: Purchase) (edit: PurchaseEdit) dispatch =
    let field = "border border-gray-300 px-2 py-1 outline-none focus:border-gray-500"

    let button (kind: string) (text: string) (onClick: unit -> unit) =
        Html.button
            [ prop.type' kind
              prop.className "border border-gray-300 px-3 py-1 text-sm text-gray-700 hover:bg-gray-50"
              prop.text text
              if kind = "button" then
                  prop.onClick (fun _ -> onClick ()) ]

    Html.li
        [ prop.key purchase.id
          prop.children
              [ Html.form
                    [ prop.className "flex flex-wrap items-center gap-2 py-1"
                      prop.onSubmit (fun e ->
                          e.preventDefault ()
                          dispatch SaveEditPurchase)
                      prop.onKeyDown (fun e -> if e.key = "Escape" then dispatch CancelEditPurchase)
                      prop.children
                          [ Html.input
                                [ prop.className ("min-w-0 flex-1 " + field)
                                  prop.type' "text"
                                  prop.placeholder "Name"
                                  prop.ariaLabel "Name"
                                  prop.autoComplete "off"
                                  prop.autoFocus true
                                  prop.value edit.NameDraft
                                  prop.onChange (EditPurchaseName >> dispatch) ]
                            Html.input
                                [ prop.className ("w-24 text-right " + field)
                                  prop.type' "text"
                                  prop.placeholder "Price"
                                  prop.ariaLabel "Price"
                                  prop.autoComplete "off"
                                  prop.custom ("inputMode", "decimal")
                                  prop.value edit.PriceDraft
                                  prop.onChange (EditPurchasePrice >> dispatch) ]
                            Html.div
                                [ prop.className "flex gap-2"
                                  prop.children
                                      [ button "submit" "Save" ignore
                                        button "button" "Look up" (fun () -> dispatch (RecheckPurchase purchase.id))
                                        button "button" "Cancel" (fun () -> dispatch CancelEditPurchase) ] ] ] ] ] ]

/// A purchase, with a grocery row's manners: a tap anywhere crosses it off,
/// and it slides left to show what is behind it - the way to the shop, kept
/// there so that checking something off never opens a page by accident. The
/// price sits at the right edge, over the total.
let private purchaseRow (model: Model) (purchase: Purchase) dispatch =
    let isDone = purchase.``done`` <> 0
    let swiped = model.SwipedItem = Some purchase.id
    let label = Shared.Purchase.label purchase.name purchase.url
    let onDone isDone = dispatch (SetPurchaseDone(purchase.id, isDone))

    // Nothing to say about a price that is there, wherever it came from.
    let missing =
        match purchase.price, purchase.status with
        | _, Shared.Purchase.Pending -> "looking it up…"
        | "", Shared.Purchase.Failed -> "couldn't look it up"
        | "", _ -> "no price found"
        | _ -> ""

    // Another member's client could have written anything; only a web link is
    // made into one.
    let link = Shared.Purchase.link purchase.url

    // A press on one of these is its own, not the start of one on the row.
    let button (className: string) (label: string) (text: string) (msg: Msg) =
        Html.button
            [ prop.type' "button"
              prop.className ("shrink-0 text-gray-400 " + className)
              prop.ariaLabel label
              prop.text text
              prop.onPointerDown (fun e -> e.stopPropagation ())
              prop.onClick (fun _ -> dispatch msg) ]

    Html.li
        [ prop.key purchase.id
          prop.className "relative overflow-hidden"
          prop.children
              [ // Behind the row, uncovered as it slides left. A keyboard can't
                // slide it, so getting here with Tab does.
                match link with
                | Some url ->
                    Html.a
                        [ // w-22 is `Swipe.width`.
                          prop.className "absolute inset-y-0 right-0 flex w-22 items-center justify-center bg-gray-800 text-sm font-medium text-white"
                          prop.href url
                          prop.target "_blank"
                          prop.rel "noopener noreferrer"
                          prop.ariaLabel $"Open {label}"
                          prop.text "Open"
                          prop.onFocus (fun _ -> if not swiped then dispatch (SwipeItem(Some purchase.id)))
                          prop.onClick (fun _ -> dispatch (SwipeItem None)) ]
                | None -> Html.none
                Html.div
                    [ prop.className (
                          "swipe-row relative flex cursor-pointer select-none items-start gap-2 bg-white py-1 transition-[translate] duration-200 lg:items-center"
                          + (if swiped then " -translate-x-22" else " translate-x-0")
                      )
                      prop.onPointerDown (fun e ->
                          if e.button = 0 then
                              e.currentTarget?setPointerCapture (e.pointerId)
                              Swipe.start e swiped 1
                              Press.start e ignore)
                      prop.onPointerMove (fun e -> if Swipe.move e then Press.cancel () else Press.move e)
                      prop.onPointerCancel (fun _ ->
                          Swipe.finish () |> ignore
                          Press.cancel ())
                      prop.onPointerUp (fun _ ->
                          match Swipe.finish () with
                          | Some isOpen ->
                              Press.cancel ()
                              dispatch (SwipeItem(if isOpen && link.IsSome then Some purchase.id else None))
                          | None ->
                              match Press.finish () with
                              | Press.Tap when swiped -> dispatch (SwipeItem None)
                              | Press.Tap -> onDone (not isDone)
                              | Press.LongPress
                              | Press.NoPress -> ())
                      prop.onContextMenu (fun e -> e.preventDefault ())
                      prop.children
                          [ // Drawn for the pointer - the row takes the tap - but still
                            // the keyboard's.
                            Html.input
                                [ prop.type' "checkbox"
                                  prop.className "pointer-events-none mt-1 shrink-0 lg:mt-0"
                                  prop.ariaLabel $"Cross off {label}"
                                  prop.isChecked isDone
                                  prop.onChange onDone ]
                            Html.div
                                [ prop.className "flex min-w-0 flex-1 flex-col lg:flex-row lg:items-center lg:gap-2"
                                  prop.children
                                      [ Html.span
                                            [ prop.className ("min-w-0 truncate " + (if isDone then "text-gray-400 line-through" else ""))
                                              prop.title label
                                              prop.text label ]
                                        noteSpan
                                            ("shrink-0 text-sm " + (if isDone then "text-gray-300" else "text-gray-400"))
                                            (Shared.Note.text
                                                [ // First, since a phone cuts the end off.
                                                  missing
                                                  if link.IsSome then Shared.Purchase.host purchase.url
                                                  Shared.Note.addedBy (whoAdded model purchase.user_id) ]) ] ]
                            match Shared.Purchase.cents purchase.price with
                            | Some cents ->
                                Html.span
                                    [ prop.className ("shrink-0 tabular-nums " + (if isDone then "text-gray-400 line-through" else ""))
                                      prop.text (Shared.Purchase.money purchase.currency cents) ]
                            | None -> Html.none
                            button "text-sm hover:text-gray-900" $"Edit {label}" "Edit" (StartEditPurchase purchase.id)
                            button "icon-btn px-1 hover:text-red-600" $"Remove {label}" "×" (ConfirmPurchaseRemove purchase.id) ] ] ] ]

let private purchasesPage (model: Model) dispatch =
    let list = currentPurchaseList model

    let purchases =
        match list with
        | Some list -> model.Purchases |> List.filter (fun p -> p.list_id = list.id)
        | None -> []

    let todo, ``done`` = purchases |> List.partition (fun p -> p.``done`` = 0)

    let row (purchase: Purchase) =
        match model.EditingPurchase with
        | Some edit when edit.PurchaseId = purchase.id -> purchaseEditRow purchase edit dispatch
        | _ -> purchaseRow model purchase dispatch

    let total (purchases: Purchase list) =
        Shared.Purchase.total (purchases |> List.map (fun p -> p.price, p.currency))

    let unpriced = purchases |> List.filter (fun p -> (Shared.Purchase.cents p.price).IsNone) |> List.length

    Html.div
        [ match list with
          | Some list ->
              // Bottom-left, as on the other lists.
              Html.p
                  [ prop.className "fixed bottom-safe-4 left-4 z-50 flex h-9 items-center rounded-full bg-white px-3 text-sm text-gray-500 shadow-lg shadow-black/15"
                    prop.text (createdAge list.created_at) ]
              Html.div
                  [ prop.className "mb-3 flex items-center justify-between gap-3 lg:justify-start"
                    prop.children
                        [ Html.h2 [ prop.className "min-w-0 truncate text-lg font-semibold"; prop.title list.name; prop.text list.name ]
                          Html.button
                              [ prop.type' "button"
                                prop.className "border border-gray-300 px-3 py-1 text-gray-700 hover:bg-gray-50"
                                prop.text "Archive"
                                prop.onClick (fun _ -> dispatch (ConfirmArchive CurrentPurchaseList)) ] ] ]
          | None ->
              Html.p
                  [ prop.className "mb-3 text-gray-500"
                    prop.text "Nothing on the list yet. Paste a link to something you're thinking of buying, and look the list over at the end of the week." ]
          Html.div
              [ // Wide enough for a product's name, not so wide that its price is
                // out of sight of it.
                prop.className "lg:max-w-4xl"
                prop.children
                    [ Html.ul
                          [ prop.className "flex flex-col gap-1"
                            prop.children
                                [ yield! List.map row todo
                                  newPurchaseRow model.NewPurchase dispatch
                                  yield! List.map row ``done`` ] ]
                      if not purchases.IsEmpty then
                          Html.div
                              [ prop.className "mt-3 border-t border-gray-200 pt-2 text-right"
                                prop.children
                                    [ Html.p
                                          [ prop.className "font-semibold tabular-nums"
                                            prop.text $"Total {total purchases}" ]
                                      match
                                          Shared.Note.text
                                              [ if not ``done``.IsEmpty then $"{total todo} not crossed off"
                                                if unpriced > 0 then $"{unpriced} without a price" ]
                                      with
                                      | "" -> Html.none
                                      | note -> Html.p [ prop.className "text-sm text-gray-400"; prop.text note ] ] ] ] ] ]

/// The blank row under a menu entry. Same manners as the grocery list's
/// (Enter adds and keeps focus; tapping away adds too), without a checkbox.
let private newSideRow (entryId: string) (text: string) dispatch =
    Html.li
        [ // Keyed, like the rows above it, so adding a side keeps this input
          // mounted and focused for the next one.
          prop.key "new"
          prop.children
              [ Html.form
                    [ prop.onSubmit (fun e ->
                          e.preventDefault ()
                          dispatch (AddSide entryId))
                      prop.children
                          [ Html.input
                                [ prop.className "w-full bg-transparent py-0.5 text-sm outline-none placeholder:text-gray-400"
                                  prop.type' "text"
                                  prop.placeholder "Add a side"
                                  prop.ariaLabel "Add a side"
                                  prop.autoComplete "off"
                                  prop.custom ("enterKeyHint", "done")
                                  prop.value text
                                  prop.onChange (fun (t: string) -> dispatch (NewSideChanged(entryId, t)))
                                  prop.onBlur (fun _ -> dispatch (AddSide entryId)) ] ] ] ] ]

/// The sides under one menu entry, hung off a guide line beneath its title.
let private sidesTree (entryId: string) (sides: MenuSide list) (draft: string) dispatch =
    Html.ul
        [ // Indented past the number and × so the line starts under the title.
          prop.className "ml-6 flex flex-col border-l border-gray-200 pl-3 lg:ml-10"
          prop.children
              [ for side in sides do
                    Html.li
                        [ prop.key side.id
                          prop.className "flex items-center gap-2 py-0.5 text-sm"
                          prop.children
                              [ Html.span [ prop.text side.name ]
                                Html.button
                                    [ prop.type' "button"
                                      prop.className "icon-btn px-1 text-gray-400 hover:text-red-600"
                                      prop.title "Remove side"
                                      prop.text "×"
                                      prop.onClick (fun _ -> dispatch (RemoveSide side.id)) ] ] ]
                newSideRow entryId draft dispatch ] ]

let private confirmMenuRemoveModal (entry: MenuRecipe) (recipe: Recipe) dispatch =
    confirmModal $"Remove \"{recipe.title}\" from the menu?" "Remove" Danger CancelMenuRemove (RemoveFromMenu entry.id) dispatch

/// Archiving clears the page; a new list or menu starts on the next add.
let private confirmArchiveModal (what: Archivable) (name: string) dispatch =
    let thing =
        match what with
        | CurrentShoppingList -> "grocery list"
        | CurrentMenu -> "menu"
        | CurrentPurchaseList -> "shopping list"

    confirmModal $"Archive {thing} \"{name}\"? A new one starts the next time you add something." "Archive" Primary CancelArchive (Archive what) dispatch

/// The current menu: its recipes in the order they were added, each with a
/// badge when the current grocery list already has all its ingredients.
let private menuPage (model: Model) dispatch =
    let menu = currentMenu model
    let shown = currentMenuEntries model

    Html.div
        [ match menu with
          | Some menu ->
              // Bottom-left, on the same line as the menu button bottom-right;
              // the same white pill, since it floats over the list.
              Html.p
                  [ prop.className "fixed bottom-safe-4 left-4 z-50 flex h-9 items-center rounded-full bg-white px-3 text-sm text-gray-500 shadow-lg shadow-black/15"
                    prop.text (createdAge menu.created_at) ]
              // As tall as the recipe list's "New Recipe" button, so the two
              // lists start on the same line. Phones: name left, button at the
              // right edge. Desktop: both on the left.
              Html.div
                  [ prop.className "mb-3 flex h-8 items-center justify-between gap-3 lg:justify-start"
                    prop.children
                        [ // One line, cut with an ellipsis: the name has two random
                          // words on the end and the buttons keep their room.
                          Html.h2 [ prop.className "min-w-0 truncate text-lg font-semibold"; prop.title menu.name; prop.text menu.name ]
                          Html.div
                              [ prop.className "flex shrink-0 items-center gap-2"
                                prop.children
                                    [ Html.button
                                          [ prop.type' "button"
                                            prop.className "border border-gray-300 px-3 py-1 text-gray-700 hover:bg-gray-50 disabled:opacity-50"
                                            prop.text "Print"
                                            prop.disabled shown.IsEmpty
                                            prop.onClick (fun _ -> dispatch PrintMenu) ]
                                      Html.button
                                          [ prop.type' "button"
                                            prop.className "border border-gray-300 px-3 py-1 text-gray-700 hover:bg-gray-50"
                                            prop.text "Archive"
                                            prop.onClick (fun _ -> dispatch (ConfirmArchive CurrentMenu)) ] ] ] ] ]
          | None -> Html.none
          match shown with
          | [] -> Html.p "No recipes on the menu yet. Use the + next to a recipe to add it."
          | shown ->
              Html.ul
                  [ prop.className "flex flex-col gap-1"
                    prop.children
                        [ for i, (e, r) in List.indexed shown do
                              let inShoppingList =
                                  Db.allIngredientsPresent model.ShoppingLists model.ShoppingItems (ingredientsOf r)

                              Html.li
                                  [ prop.key e.id
                                    prop.children
                                        [ Html.div
                                              [ prop.className "flex items-start gap-2 lg:items-center"
                                                prop.children
                                                    [ // Same left edge and padding as the × on the
                                                      // recipe list, so the two pages line up.
                                                      // `items-start`, since the title and its notes
                                                      // stack beside them on a phone.
                                                      Html.span
                                                          [ prop.className "w-6 shrink-0 px-1 text-left text-sm text-gray-500 tabular-nums"
                                                            prop.text $"{i + 1}." ]
                                                      Html.button
                                                          [ prop.type' "button"
                                                            prop.className "icon-btn -ml-2 px-1 text-gray-400 hover:text-red-600"
                                                            prop.title "Remove from menu"
                                                            prop.text "×"
                                                            prop.onClick (fun _ -> dispatch (ConfirmMenuRemove e.id)) ]
                                                      // Phones: the note goes under the title,
                                                      // indented a little, rather than crowding
                                                      // it off the line; `contents` puts it
                                                      // back on it at md.
                                                      Html.div
                                                          [ prop.className
                                                                "flex min-w-0 flex-1 flex-col items-start lg:contents"
                                                            prop.children
                                                                [ titleWithTime r dispatch
                                                                  noteSpan
                                                                      "text-sm text-gray-400"
                                                                      (Shared.Note.text
                                                                          [ Shared.Note.addedBy (whoAdded model e.user_id)
                                                                            if inShoppingList then "in groceries" ]) ] ] ] ]
                                          sidesTree
                                              e.id
                                              (model.MenuSides |> List.filter (fun s -> s.menu_recipe_id = e.id))
                                              (model.NewSides.TryFind e.id |> Option.defaultValue "")
                                              dispatch ] ] ] ]
          let pending =
              model.PendingMenuRemove
              |> Option.bind (fun id -> model.MenuRecipes |> List.tryFind (fun e -> e.id = id))
              |> Option.bind (fun e -> findRecipe e.recipe_id model.Recipes |> Option.map (fun r -> e, r))

          match pending with
          | Some(entry, recipe) -> confirmMenuRemoveModal entry recipe dispatch
          | None -> Html.none ]

// ---------------------------------------------------------------------------
// Settings: the pantry in the header
// ---------------------------------------------------------------------------

/// The current pantry's id as a QR code. Its own component because drawing one
/// is a promise: the id goes in and a PNG comes back a tick later.
[<ReactComponent>]
let private PantryCode (id: string) =
    let src, setSrc = React.useState ""

    React.useEffect ((fun () -> Qr.toDataUrl id |> Promise.iter setSrc), [| box id |])

    Html.div
        [ prop.className "flex h-40 w-40 items-center justify-center border border-gray-200 bg-white"
          prop.children
              [ if src = "" then
                    Html.span [ prop.className "text-sm text-gray-400"; prop.text "Drawing…" ]
                else
                    Html.img
                        [ prop.className "h-full w-full"
                          prop.src src
                          prop.alt $"QR code for pantry {Shared.Pantry.shortId id}" ] ] ]

/// The camera, over the page, while a code is being read. A component of its
/// own so the video element is on screen before the camera is handed it, and
/// so however the scanner closes - the code read, Cancel, the backdrop, or
/// leaving the page - the camera goes off with it.
[<ReactComponent>]
let private ScanPanel (onFound: string -> unit, onError: string -> unit, onCancel: unit -> unit) =
    let video = React.useElementRef ()
    // Refs so the camera, started once, always calls the latest of these.
    let found = React.useRef onFound
    found.current <- onFound
    let failed = React.useRef onError
    failed.current <- onError

    let mount () : unit -> unit =
        match video.current with
        | Some el -> Qr.scan (unbox el) (fun text -> found.current text) (fun message -> failed.current message)
        | None -> id

    React.useEffect (mount, [||])

    Html.div
        [ prop.className "fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4"
          prop.onClick (fun _ -> onCancel ())
          prop.children
              [ Html.div
                    [ prop.className "flex w-full max-w-sm flex-col gap-3 rounded bg-white p-4"
                      prop.onClick (fun e -> e.stopPropagation ())
                      prop.children
                          [ Html.p
                                [ prop.className "text-sm text-gray-600"
                                  prop.text "Point the camera at a pantry's QR code." ]
                            Html.video
                                [ prop.ref video
                                  prop.className "aspect-square w-full bg-black object-cover"
                                  prop.muted true
                                  // iOS plays video full screen unless told not to.
                                  prop.custom ("playsInline", true) ]
                            Html.div
                                [ prop.className "flex justify-end"
                                  prop.children
                                      [ Html.button
                                            [ prop.type' "button"
                                              prop.className "px-3 py-1 text-gray-600 hover:text-gray-900"
                                              prop.text "Cancel"
                                              prop.onClick (fun _ -> onCancel ()) ] ] ] ] ] ] ]

/// Taking someone out of a pantry, or turning down their request: both lose
/// them their way in, so both are asked about first.
let private confirmMemberRemoveModal (entry: PantryMember) dispatch =
    let who = Shared.Pantry.memberName entry.name entry.email entry.user_id

    if entry.status = Shared.Pantry.Approved then
        confirmModal
            $"Take {who} out of this pantry? What they have added to it stays."
            "Remove"
            Danger
            CancelMemberRemove
            (RemoveMember entry.id)
            dispatch
    else
        confirmModal
            $"Turn down {who}'s request to join?"
            "Turn down"
            Danger
            CancelMemberRemove
            (RemoveMember entry.id)
            dispatch

/// One person in the pantry: who they are, then what is true of them (you, the
/// owner, still waiting), then what the owner can do about it. The actions
/// follow the name rather than float at the far edge, as they do on a tag row.
let private memberRow (entry: PantryMember) (isOwner: bool) (isMe: bool) (canManage: bool) dispatch =
    let badge (text: string) =
        Html.span [ prop.className "bg-gray-100 px-1.5 py-0.5 text-xs text-gray-600"; prop.text text ]

    let pending = entry.status <> Shared.Pantry.Approved

    Html.li
        [ prop.key entry.id
          prop.className "flex items-center gap-2 py-1"
          prop.children
              [ Html.span
                    [ prop.className "min-w-0 truncate"
                      prop.text (Shared.Pantry.memberName entry.name entry.email entry.user_id) ]
                if isOwner then badge "Owner"
                if isMe then badge "You"
                if pending then badge "Pending approval"

                if canManage && pending then
                    Html.button
                        [ prop.type' "button"
                          prop.className "border border-gray-300 px-2 py-0.5 text-sm text-gray-700 hover:bg-gray-50"
                          prop.text "Approve"
                          prop.onClick (fun _ -> dispatch (ApproveMember entry.id)) ]

                if canManage then
                    Html.button
                        [ prop.type' "button"
                          prop.className "icon-btn px-1 text-gray-400 hover:text-red-600"
                          prop.title (if pending then "Turn down" else "Remove from pantry")
                          prop.text "×"
                          prop.onClick (fun _ -> dispatch (ConfirmMemberRemove entry.id)) ] ] ]

/// The settings page: the pantry the header is on. Its name, the code that
/// lets someone else in, and everyone who is in it or has asked to be.
/// Renaming and letting people in belong to the owner; a member sees the same
/// page without those.
/// The pantry's home Walmart: what the aisles on the grocery list are of.
let private homeStore (model: Model) (pantry: Db.Pantry) (owner: bool) dispatch =
    let button (kind: string) (text: string) (msg: Msg option) =
        Html.button
            [ prop.type' kind
              prop.className "border border-gray-300 px-3 py-1 text-gray-700 hover:bg-gray-50 disabled:opacity-50"
              prop.text text
              match msg with
              | Some msg -> prop.onClick (fun _ -> dispatch msg)
              | None -> () ]

    Html.div
        [ prop.className "flex flex-col gap-2"
          prop.children
              [ Html.h3 [ prop.className "text-sm font-semibold text-gray-500"; prop.text "Home Walmart" ]
                match model.StoreSearch with
                | Some search when owner ->
                    Html.form
                        [ prop.className "flex items-center gap-2"
                          prop.onSubmit (fun e ->
                              e.preventDefault ()
                              dispatch SearchStores)
                          prop.children
                              [ Html.input
                                    [ prop.className "min-w-0 flex-1 rounded border border-gray-300 px-2 py-1"
                                      prop.type' "text"
                                      prop.placeholder "ZIP code, or city and state"
                                      prop.ariaLabel "ZIP code, or city and state"
                                      prop.autoComplete "off"
                                      prop.autoFocus true
                                      prop.value search.Typed
                                      prop.onChange (StoreSearchChanged >> dispatch) ]
                                button "submit" (if search.Searching then "Looking…" else "Find") None
                                button "button" "Cancel" (Some CancelStoreSearch) ] ]

                    match search.Found with
                    | None -> Html.none
                    | Some [] -> Html.p [ prop.className "text-sm text-gray-500"; prop.text "No Walmart found there." ]
                    | Some stores ->
                        Html.ul
                            [ prop.className "flex flex-col"
                              prop.children
                                  [ for store in stores ->
                                        Html.li
                                            [ prop.key store.Id
                                              prop.children
                                                  [ Html.button
                                                        [ prop.type' "button"
                                                          prop.className "w-full border-b border-gray-200 py-2 text-left hover:bg-gray-50"
                                                          prop.text store.Address
                                                          prop.onClick (fun _ -> dispatch (PickStore store)) ] ] ] ] ]
                | _ ->
                    if pantry.walmart_store <> "" then
                        Html.p pantry.walmart_address

                    Html.p
                        [ prop.className "max-w-sm text-sm text-gray-500"
                          prop.text (
                              if pantry.walmart_store <> "" then
                                  "Groceries show the aisle this store keeps them in, when it says."
                              elif owner then
                                  "Pick the one you shop at, and groceries will show which aisle they are in."
                              else
                                  "The owner can pick one, and groceries will show which aisle they are in."
                          ) ]

                    if owner then
                        Html.div
                            [ prop.className "flex gap-2"
                              prop.children
                                  [ button "button" (if pantry.walmart_store = "" then "Pick a Walmart" else "Change") (Some StartStoreSearch)
                                    if pantry.walmart_store <> "" then
                                        button "button" "Remove" (Some(PickStore { Id = ""; Address = "" })) ] ] ] ]

let private settingsPage (model: Model) dispatch =
    let owner = ownsCurrent model
    let section = "text-sm font-semibold text-gray-500"

    Html.div
        [ prop.className "flex max-w-2xl flex-col gap-6"
          prop.children
              [ match currentPantry model with
                | None ->
                    Html.p
                        [ prop.className "text-gray-500"
                          prop.text "Your pantry hasn't arrived yet. It will be here as soon as this device has synced." ]
                | Some pantry ->
                    Html.div
                        [ prop.className "flex flex-col gap-2"
                          prop.children
                              [ Html.h2 [ prop.className "text-lg font-semibold"; prop.text "Pantry" ]
                                if owner then
                                    // A form of its own, so Enter saves the name
                                    // and nothing else on the page.
                                    Html.form
                                        [ prop.className "flex items-center gap-2"
                                          prop.onSubmit (fun e ->
                                              e.preventDefault ()
                                              dispatch SavePantryName)
                                          prop.children
                                              [ Html.input
                                                    [ prop.className "min-w-0 flex-1 rounded border border-gray-300 px-2 py-1"
                                                      prop.type' "text"
                                                      prop.ariaLabel "Pantry name"
                                                      prop.autoComplete "off"
                                                      prop.value (defaultArg model.PantryNameEdit pantry.name)
                                                      prop.onChange (EditPantryName >> dispatch) ]
                                                Html.button
                                                    [ prop.type' "submit"
                                                      prop.className "bg-blue-600 px-3 py-1 text-white hover:bg-blue-700"
                                                      prop.text "Save" ] ] ]
                                else
                                    Html.p [ prop.className "font-semibold"; prop.text pantry.name ]
                                // The whole id, not the short form the header
                                // shows: this is the one to read out or type.
                                Html.p [ prop.className "text-sm break-all text-gray-500"; prop.text pantry.id ]
                                if not owner then
                                    Html.p
                                        [ prop.className "text-sm text-gray-500"
                                          prop.text "Its owner looks after the name and who is in it. Everything inside it is yours to change." ] ] ]
                    homeStore model pantry owner dispatch
                    Html.div
                        [ prop.className "flex flex-col gap-2"
                          prop.children
                              [ Html.h3 [ prop.className section; prop.text "Pantry code" ]
                                PantryCode pantry.id
                                Html.p
                                    [ prop.className "max-w-sm text-sm text-gray-500"
                                      prop.text
                                          (if owner then
                                               "Anyone who scans this asks to join. They are in once you approve them below."
                                           else
                                               "Anyone who scans this asks to join, and the owner lets them in.") ]
                                Html.div
                                    [ prop.className "flex items-center gap-2"
                                      prop.children
                                          [ Html.button
                                                [ prop.type' "button"
                                                  prop.className
                                                      "icon-btn flex h-9 w-9 items-center justify-center border border-gray-300 text-gray-600 hover:bg-gray-50"
                                                  prop.title "Share this pantry's code"
                                                  prop.ariaLabel "Share this pantry's code"
                                                  prop.onClick (fun _ -> dispatch SharePantryCode)
                                                  prop.children [ shareIcon ] ]
                                            Html.button
                                                [ prop.type' "button"
                                                  prop.className
                                                      "icon-btn flex h-9 w-9 items-center justify-center border border-gray-300 text-gray-600 hover:bg-gray-50"
                                                  prop.title "Scan a pantry's code"
                                                  prop.ariaLabel "Scan a pantry's code"
                                                  prop.onClick (fun _ -> dispatch StartScan)
                                                  prop.children [ cameraIcon ] ] ] ] ] ]
                    Html.div
                        [ prop.className "flex flex-col gap-1"
                          prop.children
                              [ Html.h3 [ prop.className section; prop.text "Members" ]
                                Html.ul
                                    [ prop.className "flex flex-col gap-1"
                                      prop.children
                                          [ for entry in currentMembers model ->
                                                memberRow
                                                    entry
                                                    (entry.user_id = pantry.user_id)
                                                    (entry.user_id = userId model)
                                                    // The owner is in the pantry
                                                    // for good; everyone else is
                                                    // theirs to add and remove.
                                                    (owner && entry.user_id <> pantry.user_id)
                                                    dispatch ] ] ] ] ] ]

[<ReactComponent>]
let View () =
    let model, dispatch = React.useElmish (init, update)

    // Names from every recipe, for the editor's completions. Recomputed only when the synced list changes.
    let known =
        React.useMemo (
            (fun () ->
                let recipes = model.Recipes |> List.map (fun r -> (Cooklang.parse r.body).Recipe)

                { CooklangEditor.KnownNames.Ingredients =
                    recipes |> List.collect Cooklang.ingredients |> List.map (fun i -> i.Name) |> List.distinct
                  CooklangEditor.KnownNames.Cookware =
                    recipes |> List.collect Cooklang.cookware |> List.map (fun c -> c.Name) |> List.distinct }),
            [| box model.Recipes |]
        )

    match model.Session, model.Page with
    // The legal pages need no session, so they never wait on one.
    | _, Terms -> termsPage dispatch
    | _, Privacy -> privacyPage dispatch
    | Checking, _ -> loadingPage dispatch
    | SignedOut, _ -> loginPage dispatch
    | SignedIn _, Login -> loadingPage dispatch
    // Nothing the shell shows makes sense without a pantry: every page reads
    // one pantry's rows, and the header has nothing to name.
    | SignedIn _, _ when model.Pantry.IsNone -> waitingPage model.Sync.Failing dispatch
    | SignedIn user, _ ->
        Html.div
            [ let choices = pantryChoices model

              let syncing = model.SyncRequestedAt.IsSome

              navBar model.Page user choices model.Pantry syncing dispatch
              mobileMenu model.Page user choices model.Pantry syncing model.MenuOpen dispatch
              Html.main
                  [ // Enough bottom padding that the last row scrolls clear of the
                    // fixed "Created" pill and menu button.
                    prop.className "px-4 pt-safe-3 pb-safe-24 lg:py-3"
                    prop.children
                        [ match model.Page with
                          | RecipeList -> listPage model known dispatch
                          | RecipeDetail id -> detailPage model id known dispatch
                          | Groceries -> groceriesPage model dispatch
                          | Menu -> menuPage model dispatch
                          | Purchases -> purchasesPage model dispatch
                          | Settings -> settingsPage model dispatch
                          | Login
                          | Terms
                          | Privacy -> Html.none
                          | NotFound -> Html.p "Page not found." ] ]
              match model.PendingShoppingAdd |> Option.bind (fun id -> findRecipe id model.Recipes) with
              | Some recipe -> confirmShoppingAddModal recipe dispatch
              | None -> Html.none
              match model.PendingDelete |> Option.bind (fun id -> findRecipe id model.Recipes) with
              | Some recipe -> confirmDeleteModal recipe dispatch
              | None -> Html.none
              match model.PendingTagDelete |> Option.bind (fun id -> model.Tags |> List.tryFind (fun t -> t.id = id)) with
              | Some tag ->
                  confirmTagDeleteModal tag (model.RecipeTags |> List.filter (fun l -> l.tag_id = tag.id) |> List.length) dispatch
              | None -> Html.none
              match model.PendingPurchaseRemove |> Option.bind (fun id -> findPurchase id model) with
              | Some purchase -> confirmPurchaseRemoveModal purchase dispatch
              | None -> Html.none
              match model.PendingMemberRemove |> Option.bind (fun id -> model.Members |> List.tryFind (fun m -> m.id = id)) with
              | Some entry -> confirmMemberRemoveModal entry dispatch
              | None -> Html.none
              if model.Scanning then
                  ScanPanel(
                      (fun text -> dispatch (Scanned text)),
                      (fun message -> dispatch (ScanFailed message)),
                      (fun () -> dispatch StopScan)
                  )
              match model.PendingArchive with
              | Some CurrentShoppingList ->
                  match currentList model with
                  | Some list -> confirmArchiveModal CurrentShoppingList list.name dispatch
                  | None -> Html.none
              | Some CurrentMenu ->
                  match currentMenu model with
                  | Some menu -> confirmArchiveModal CurrentMenu menu.name dispatch
                  | None -> Html.none
              | Some CurrentPurchaseList ->
                  match currentPurchaseList model with
                  | Some list -> confirmArchiveModal CurrentPurchaseList list.name dispatch
                  | None -> Html.none
              | None -> Html.none
              // Bottom centre, above the phone's bottom row (menu button,
              // "Created"): the update bar, if any, over the passing toast.
              Html.div
                  [ prop.className
                        "pointer-events-none fixed bottom-safe-16 left-1/2 z-50 flex -translate-x-1/2 flex-col items-center gap-2 lg:bottom-6"
                    prop.children
                        [ match model.Update with
                          | Some reload ->
                              Html.div
                                  [ prop.className
                                        "toast-in pointer-events-auto flex items-center gap-3 bg-ink px-3 py-2 text-sm text-white shadow-lg"
                                    prop.role "status"
                                    prop.children
                                        [ Html.span [ prop.text "Update available" ]
                                          Html.button
                                              [ prop.type' "button"
                                                prop.className "font-semibold text-brand"
                                                prop.text "Reload"
                                                prop.onClick (fun _ -> reload ()) ] ] ]
                          | None -> Html.none
                          match model.Toast with
                          | Some t ->
                              // Keyed by sequence so a new toast re-runs the animation.
                              Html.div
                                  [ prop.key t.Seq
                                    prop.className (
                                        (if t.Leaving then "toast-out" else "toast-in")
                                        + " flex items-center gap-3 bg-ink px-3 py-2 text-sm text-white shadow-lg"
                                        // Only a toast with an Undo on it takes taps;
                                        // the rest let them through to the page.
                                        + (if t.Undo.IsSome then " pointer-events-auto" else "")
                                    )
                                    prop.role "status"
                                    prop.children
                                        [ if t.Text <> "" then
                                              Html.span [ prop.text t.Text ]

                                          match t.Undo with
                                          | Some what ->
                                              let undo =
                                                  match what with
                                                  | Grocery id -> SetShoppingItemDone(id, false)
                                                  | Bought id -> SetPurchaseDone(id, false)

                                              Html.button
                                                  [ prop.type' "button"
                                                    prop.className "font-semibold text-brand"
                                                    prop.text "Undo"
                                                    prop.onClick (fun _ -> dispatch undo) ]
                                          | None -> Html.none ] ]
                          | None -> Html.none ] ] ]

let root = ReactDOM.createRoot (document.getElementById "root")
root.render (View())
