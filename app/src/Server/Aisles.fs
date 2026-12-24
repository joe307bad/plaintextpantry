/// Which aisle each thing on a grocery list is in, at the pantry's home
/// Walmart.
///
/// Two SerpApi requests per thing: a search at that store, for the product its
/// name stands for ("parmesan"), and that product, for where the store keeps
/// it - or a third, for the next likeliest product, when it doesn't say. What
/// comes back is kept for two months, and shared by every pantry with the same
/// store, so a list of the usual things costs nothing. The rest goes through
/// `Db.claimLookup` like any other lookup, and stops short of the limits,
/// leaving some of each for the prices on the shopping list.
///
/// Every lookup logs a line, "aisles: 2280 sage: ...", with what it came to,
/// or why nothing, and how long each request took.
module Server.Aisles

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Threading.Tasks
open Shared
open Server.Config

/// How looking one thing up went.
type private Outcome =
    /// The aisle, "" when the store lists none, and the product it is of.
    | Answered of aisle: string * product: string
    /// Nothing was learned; whatever next touches the list tries again.
    | Failed of why: string
    /// The hour's lookups are gone. As `Failed`, but worth another go by itself.
    | Later

/// Pantries with a second try already booked.
let private booked = ConcurrentDictionary<Guid, bool>()

/// Lookups under way, by store and item, so that a list and a recipe wanting
/// the same thing at once pay for it once.
let private underWay = ConcurrentDictionary<string * string, Lazy<Task<Outcome>>>()

/// Under what SerpApi allows (250); prices get what this leaves.
let private perHour = 200
let private keptForPrices = 50

let private ask (config: Config) (store: string) (item: string) : Task<Outcome> =
    task {
        let cs = config.ConnectionString
        let shop = "walmart." + store
        let took = ResizeArray<string>()

        /// One request, if allowed: what it said, or how that ends things.
        let request (step: string) (about: string) (send: unit -> Task<'a option * int>) : Task<Result<'a, Outcome>> =
            task {
                match! Db.claimLookup cs "serpapi" (config.SerpApiLimit - keptForPrices) perHour shop $"{step} {about}" with
                | Error refusal ->
                    took.Add $"{step} not allowed ({refusal})"

                    return
                        Error(
                            match refusal with
                            | Db.ThisHour -> Later
                            | Db.AskedAlready -> Failed "tried twice today"
                            | Db.Spent _ -> Failed "monthly limit reached"
                            | Db.Resting -> Failed "Walmart lookup is paused"
                        )
                | Ok claim ->
                    let clock = Stopwatch.StartNew()
                    let! answer, status = send ()
                    let seconds = clock.Elapsed.TotalSeconds.ToString "0.0"
                    took.Add $"{step} {about} {status} {seconds}s"
                    do! Db.settleLookup cs claim status

                    return
                        match answer with
                        | Some answer -> Ok answer
                        | None when status = 0 -> Error(Failed "Walmart lookup timed out")
                        | None -> Error(Failed $"Walmart lookup failed ({status})")
            }

        /// The first of the products that has an aisle.
        let rec firstAisle (products: string list) (seen: string) : Task<Outcome> =
            task {
                match products with
                | [] -> return Answered("", seen)
                | product :: others ->
                    match! request "aisle" product (fun () -> Product.walmartAisle config.SerpApiKey store product) with
                    // The next one going wrong doesn't undo what the first said.
                    | Error _ when seen <> "" -> return Answered("", seen)
                    | Error outcome -> return outcome
                    | Ok(title, "") -> return! firstAisle others (if seen = "" then title else seen)
                    | Ok(title, aisle) -> return Answered(aisle, title)
            }

        let! outcome =
            task {
                match! request "find" item (fun () -> Product.searchWalmart config.SerpApiKey store item) with
                | Error outcome -> return outcome
                | Ok products -> return! firstAisle products ""
            }

        let result =
            match outcome with
            | Answered("", "") -> "NO PRODUCT FOUND"
            | Answered("", product) -> $"NO AISLE LISTED for \"{product}\""
            | Answered(aisle, product) -> $"{aisle}, \"{product}\""
            | Failed why -> $"FAILED, {why}"
            | Later -> "PUT OFF, hourly limit"

        let steps = String.Join("; ", took)
        eprintfn "aisles: %s %s: %s [%s]" store item result steps
        return outcome
    }

/// Finds one thing and writes it down for the pantry. `again` asks afresh
/// about what was asked before and had no aisle.
let private lookUp (config: Config) (pantry: Guid) (store: string) (again: bool) (item: string) : Task<Outcome> =
    task {
        let cs = config.ConnectionString

        try
            let! outcome =
                task {
                    match! Db.knownAisle cs store item with
                    | Some(aisle, product) when aisle <> "" || not again -> return Answered(aisle, product)
                    | _ ->
                        let key = store, item

                        try
                            return! underWay.GetOrAdd(key, (fun _ -> lazy (ask config store item))).Value
                        finally
                            underWay.TryRemove key |> ignore
                }

            match outcome with
            | Answered(aisle, product) -> do! Db.saveAisle cs pantry store item aisle product
            | _ -> ()

            return outcome
        with e ->
            eprintfn "aisles: %s %s: FAILED, %s" store item e.Message
            return Failed "something went wrong"
    }

/// Fills in the aisles of whatever is on the pantry's current list and hasn't
/// got one, all together: `Product` sees to how many are asked about at once.
/// Not waited on, and never throws.
let rec refresh (config: Config) (pantry: Guid) : unit =
    let work () : Task =
        task {
            try
                let! store, items = Db.itemsWithoutAisles config.ConnectionString pantry
                let! outcomes = items |> List.map (lookUp config pantry store false) |> Task.WhenAll

                if Array.contains Later outcomes && booked.TryAdd(pantry, true) then
                    task {
                        do! Task.Delay(TimeSpan.FromMinutes 15.)
                        booked.TryRemove pantry |> ignore
                        refresh config pantry
                    }
                    |> ignore
            with e ->
                eprintfn "aisles: %s" e.Message
        }

    if config.SerpApiKey <> "" then Task.Run(Func<Task> work) |> ignore

/// A recipe's "Look up" button, for one ingredient, on the list or not: waited
/// on, for a member of the pantry.
let answer (config: Config) (user: User) (pantry: Guid) (item: string) : Task<AisleAnswer> =
    task {
        let item = Aisle.key item
        let! store = Db.homeStoreFor config.ConnectionString user.Id pantry
        let no why = { Aisle = ""; Why = why }

        if config.SerpApiKey = "" then return no "lookups are off"
        elif store = "" then return no "no home Walmart"
        elif item = "" || item.Length > 80 then return no "name is too long"
        else
            match! lookUp config pantry store true item with
            | Answered("", "") -> return no "not found at this store"
            | Answered("", _) -> return no "no aisle listed"
            | Answered(aisle, _) -> return { Aisle = aisle; Why = "" }
            | Failed why -> return no why
            | Later -> return no "hourly limit, try later"
    }

/// `refresh`, for whichever pantries an upload could have given something to
/// look up: a new or renamed grocery, or a new home store. Checking something
/// off is neither.
let refreshAfter (config: Config) (applied: CrudOp list) =
    if config.SerpApiKey <> "" then
        let touched table (columns: string list) =
            applied
            |> List.filter (fun op ->
                op.Table = table && op.Op <> "DELETE" && (op.Op = "PUT" || columns |> List.exists op.Data.ContainsKey))
            |> List.map (fun op -> op.Id)

        let items = touched "shopping_items" [ "name"; "group_id" ]
        let pantries = touched "pantries" [ "walmart_store" ]

        if not (items.IsEmpty && pantries.IsEmpty) then
            task {
                try
                    let! ofItems = Db.pantriesOfItems config.ConnectionString items
                    for pantry in List.distinct (List.map (fun (id: string) -> Guid.Parse id) pantries @ ofItems) do refresh config pantry
                with e ->
                    eprintfn "aisles: %s" e.Message
            }
            |> ignore
