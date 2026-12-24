/// Which aisle each thing on a grocery list is in, at the pantry's home
/// Walmart.
///
/// Two SerpApi requests per thing: a search at that store, for the product its
/// name stands for ("parmesan"), and that product, for where the store keeps
/// it. What comes back is kept for two months, and shared by every pantry with
/// the same store, so a list of the usual things costs nothing. The rest goes
/// through `Db.claimLookup` like any other lookup, and stops short of the
/// limits, leaving some of each for the prices on the shopping list.
module Server.Aisles

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Shared
open Server.Config

/// How looking one thing up went.
type private Outcome =
    /// The aisle, "" when the store lists none, and the product it is of.
    | Answered of aisle: string * product: string
    /// It went wrong; whatever next touches the list tries again.
    | Failed
    /// There is no point asking about anything else for now.
    | Stop
    /// As `Stop`, but there will be within the hour.
    | Later

/// One request at a time, from one list at a time.
let private turn = new SemaphoreSlim(1)

/// Pantries with a second try already booked.
let private booked = ConcurrentDictionary<Guid, bool>()

/// The SerpApi free plan allows 50 an hour; prices get what this leaves.
let private perHour = 40
let private keptForPrices = 50

let private lookUp (config: Config) (store: string) (item: string) : Task<Outcome> =
    task {
        let cs = config.ConnectionString
        let shop = "walmart." + store

        /// One request, if allowed: what it said, or how that ends things.
        let ask (about: string) (request: unit -> Task<'a option * int>) : Task<Result<'a, Outcome>> =
            task {
                match! Db.claimLookup cs "serpapi" (config.SerpApiLimit - keptForPrices) perHour shop about with
                | Error refusal ->
                    eprintfn "aisles: not asking about %s: %A" about refusal

                    return
                        Error(
                            match refusal with
                            | Db.ThisHour -> Later
                            | Db.AskedAlready -> Failed
                            | Db.Spent _
                            | Db.Resting -> Stop
                        )
                | Ok claim ->
                    let! answer, status = request ()
                    do! Db.settleLookup cs claim status
                    return (match answer with
                            | Some answer -> Ok answer
                            | None -> Error Failed)
            }

        match! ask $"search {item}" (fun () -> Product.searchWalmart config.SerpApiKey store item) with
        | Error outcome -> return outcome
        | Ok None -> return Answered("", "")
        | Ok(Some product) ->
            match! ask $"aisle {product}" (fun () -> Product.walmartAisle config.SerpApiKey store product) with
            | Error outcome -> return outcome
            | Ok(title, aisle) -> return Answered(aisle, title)
    }

/// Looks up whatever `wanted` comes to - a store, and things by
/// `Aisle.key` - once it is this one's turn. Not waited on, and never throws.
/// `again` asks afresh about what was asked before and had no aisle.
let rec private run (config: Config) (pantry: Guid) (again: bool) (wanted: unit -> Task<string * string list>) : unit =
    let work () : Task =
        task {
            do! turn.WaitAsync()

            try
                try
                    let cs = config.ConnectionString
                    let! store, items = wanted ()
                    let mutable todo = items

                    while not todo.IsEmpty do
                        let item = todo.Head
                        todo <- todo.Tail

                        let! outcome =
                            task {
                                match! Db.knownAisle cs store item with
                                | Some(aisle, product) when aisle <> "" || not again -> return Answered(aisle, product)
                                | _ -> return! lookUp config store item
                            }

                        match outcome with
                        | Answered(aisle, product) -> do! Db.saveAisle cs pantry store item aisle product
                        | Failed -> ()
                        | Stop -> todo <- []
                        | Later ->
                            todo <- []

                            if booked.TryAdd(pantry, true) then
                                task {
                                    do! Task.Delay(TimeSpan.FromMinutes 15.)
                                    booked.TryRemove pantry |> ignore
                                    run config pantry again wanted
                                }
                                |> ignore
                with e ->
                    eprintfn "aisles: %s" e.Message
            finally
                turn.Release() |> ignore
        }

    if config.SerpApiKey <> "" then Task.Run(Func<Task> work) |> ignore

/// Fills in the aisles of whatever is on the pantry's current list and hasn't
/// got one.
let refresh (config: Config) (pantry: Guid) =
    run config pantry false (fun () -> Db.itemsWithoutAisles config.ConnectionString pantry)

/// A recipe's "Look up" button: these, on the list or not, for a member of the
/// pantry. What has an aisle already is not asked about again.
let retry (config: Config) (user: User) (pantry: Guid) (items: string list) =
    let items =
        items
        |> List.map Aisle.key
        |> List.filter (fun item -> item <> "" && item.Length <= 80)
        |> List.distinct
        |> List.truncate 60

    run config pantry true (fun () ->
        task {
            let! store = Db.homeStoreFor config.ConnectionString user.Id pantry
            return store, (if store = "" then [] else items)
        })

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
