module Server.Api

open System
open System.IO
open Giraffe
open Microsoft.Extensions.Logging
open Thoth.Json.Core
open Thoth.Json.System.Text.Json
open Shared
open Server.Config

let private json (value: IEncodable) : HttpHandler =
    fun _ ctx ->
        ctx.SetContentType "application/json; charset=utf-8"
        ctx.WriteStringAsync(Encode.toString 0 value)

/// A PowerSync token for the signed-in user. Its `sub` is what the sync
/// rules filter on (auth.user_id()), so each device only ever downloads the
/// pantries that user belongs to.
///
/// Also the one place that makes sure they have a pantry of their own: a
/// device about to sync needs something to put what it makes into, and this
/// runs before every connection, so an account that somehow has none (a
/// first sign-in, a pantry deleted) gets one back.
let private syncCredentials (config: Config) : HttpHandler =
    fun next ctx ->
        task {
            let user = (Auth.currentUser ctx).Value
            let! _ = Db.ensureOwnPantry config.ConnectionString user.Id user.Email user.Name

            let token =
                Jwt.create config.JwtSecret "powersync-dev" config.JwtAudience user.Id (TimeSpan.FromHours 1.)

            return! json (Codec.encodeCredentials { Endpoint = config.PowerSyncUrl; Token = token }) next ctx
        }

/// What an upload changed, for the usage counters: one entry per table and
/// kind of change, with how many rows there were of it. Counted from what the
/// database took, so a recipe saved twice is two writes and a write that was
/// refused is none.
let private counted (ops: CrudOp list) =
    let action (op: CrudOp) =
        match op.Op with
        | "PUT" -> "create"
        // The one update worth telling from the rest: approving a member is
        // the moment a pantry is actually shared with somebody, as against
        // the `create` above, which is only somebody asking.
        | "PATCH" when op.Table = "pantry_members" && op.Data.TryFind "status" = Some(Some Pantry.Approved) -> "approve"
        | "PATCH" -> "update"
        | _ -> "delete"

    ops
    |> List.countBy (fun op -> op.Table, action op)
    |> List.map (fun ((table, action), count) -> table, action, count)

let private remembered (p: Db.CachedProduct) : Product.Product =
    { Name = Some p.Name; Price = p.Price; Currency = p.Currency }

/// Paid lookups go one at a time, so the same product pasted twice at once is
/// found in the cache by the second.
let private paying = new System.Threading.SemaphoreSlim(1)

/// A product from the service that knows its shop, if that can be afforded.
/// Anything learned about it in the last day is used instead - including that
/// it had no price - whoever is asking; `Db.claimLookup` guards the rest.
let private buy (config: Config) (id: Product.ProductId) : System.Threading.Tasks.Task<Product.Product option> =
    task {
        let cs = config.ConnectionString
        let shop, product = Product.key id

        // SerpApi's free plan allows 50 an hour as well.
        let service, key, limit, perHour =
            match id with
            | Product.Amazon _ -> "canopy", config.CanopyApiKey, config.CanopyLimit, Int32.MaxValue
            | Product.Walmart _ -> "serpapi", config.SerpApiKey, config.SerpApiLimit, 48

        if key = "" then
            return None
        else
            do! paying.WaitAsync()

            try
                match! Db.cachedProduct cs shop product with
                | Some p when p.Age < TimeSpan.FromHours 24. -> return Some(remembered p)
                | _ ->
                    match! Db.claimLookup cs service limit perHour shop product with
                    | Error reason ->
                        eprintfn "product: not asking %s about %s %s: %A" service shop product reason
                        return None
                    | Ok claim ->
                        let! found, status = Product.lookUpService config.CanopyApiKey config.SerpApiKey id
                        do! Db.settleLookup cs claim status

                        match found with
                        | Some { Name = Some name; Price = price; Currency = currency } ->
                            do! Db.cacheProduct cs shop product name price currency
                        | _ -> ()

                        return found
            finally
                paying.Release() |> ignore
    }

/// What a link is a link to. Amazon and Walmart products are remembered, by
/// id, so the same one pasted twice - by anybody, however the link is dressed up - is
/// looked up once a day; "Look up" on the page (`again`) is somebody wanting a
/// newer price, and tries the shop's own page again for one, but never pays
/// twice in a day for it.
///
/// The page itself comes first, being free. When the shop won't show it, a
/// service that sells lookups is asked, within limits (`buy`); failing
/// everything an old price beats none, and a name off the link beats nothing.
let private product (config: Config) (again: bool) (url: string) =
    task {
        let cs = config.ConnectionString

        let recall (id: Product.ProductId option) =
            task {
                match id with
                | Some id -> return! Product.key id ||> Db.cachedProduct cs
                | None -> return None
            }

        let maxAge = if again then TimeSpan.FromMinutes 10. else TimeSpan.FromHours 24.
        let isFresh (p: Db.CachedProduct) = p.Price.IsSome && p.Age < maxAge

        let! cached = recall (Product.productId url)

        match cached with
        | Some p when isFresh p -> return Some(remembered p)
        | _ ->
            let! page, landed = Product.lookUp url
            // A short link only says which product once it has been followed.
            let id = Product.productId url |> Option.orElse (Product.productId landed)
            let! cached = recall id

            let! found =
                task {
                    match page, cached, id with
                    | Some p, _, _ -> return Some p
                    | None, Some p, _ when isFresh p -> return None
                    | None, _, Some id -> return! buy config id
                    | _ -> return None
                }

            // `buy` has remembered its own.
            match page, id with
            | Some { Name = Some name; Price = price; Currency = currency }, Some id ->
                let shop, product = Product.key id
                do! Db.cacheProduct cs shop product name price currency
            | _ -> ()

            return
                found
                |> Option.orElse (cached |> Option.map remembered)
                |> Option.orElse (
                    Product.nameInLink url
                    |> Option.orElse (Product.nameInLink landed)
                    |> Option.map (fun name -> { Name = Some name; Price = None; Currency = None })
                )
    }

/// Opens the product pages an upload asked about and writes down the name and
/// price each one gives. A row asks by arriving with - or being set back to -
/// `Purchase.Pending`, so a link pasted with no signal is looked up when the
/// device next syncs, and the answer comes back down like any other change.
///
/// Only ever handed the ops the database took. Not waited on: a slow shop is
/// no reason to hold up somebody's upload queue.
let private lookUpPurchases (config: Config) (applied: CrudOp list) =
    let asked =
        applied
        |> List.filter (fun op ->
            op.Table = "purchases" && op.Op <> "DELETE" && op.Data.TryFind "status" = Some(Some Purchase.Pending))
        // A row that is new, as against one being asked about again.
        |> List.map (fun op -> op.Id, op.Op = "PATCH")
        |> List.distinctBy fst

    for id, again in asked do
        task {
            try
                match! Db.purchaseUrl config.ConnectionString id with
                | None -> ()
                | Some url ->
                    match! product config again url with
                    | Some p ->
                        do! Db.fillPurchase config.ConnectionString id Purchase.Found p.Name p.Price p.Currency
                    | None -> do! Db.fillPurchase config.ConnectionString id Purchase.Failed None None None
            with e ->
                eprintfn "purchase %s: %s" id e.Message
        }
        |> ignore

let private upload (config: Config) : HttpHandler =
    fun next ctx ->
        task {
            let user = (Auth.currentUser ctx).Value
            use reader = new StreamReader(ctx.Request.Body)
            let! body = reader.ReadToEndAsync()

            match Decode.fromString Codec.decodeCrudOps body with
            | Error err -> return! RequestErrors.BAD_REQUEST err next ctx
            | Ok ops ->
                let! applied = Db.applyCrud config.ConnectionString user ops
                Server.Usage.changes config "app" (counted applied)
                lookUpPurchases config applied
                Aisles.refreshAfter config applied
                return! Successful.NO_CONTENT next ctx
        }

/// Walmarts to pick a home store from, by ZIP code or address.
let private walmartStores : HttpHandler =
    fun next ctx ->
        task {
            let typed = ctx.TryGetQueryStringValue "q" |> Option.defaultValue ""
            let! stores = Product.walmartStores ()

            if stores.IsEmpty then
                return! ServerErrors.SERVICE_UNAVAILABLE "No store list" next ctx
            else
                return! json (Codec.encodeStores (Product.findStores stores typed)) next ctx
        }

/// Looks up the aisle of a recipe's ingredient, and says what came of it. It
/// syncs down as well, for everybody else.
let private lookUpAisles (config: Config) : HttpHandler =
    fun next ctx ->
        task {
            let user = (Auth.currentUser ctx).Value
            let! body = ctx.ReadBodyFromRequestAsync()

            match Decode.fromString Codec.decodeAisleLookup body with
            | Error err -> return! RequestErrors.BAD_REQUEST err next ctx
            | Ok(pantry, item) ->
                match Guid.TryParse(pantry: string) with
                | true, pantry ->
                    let! answer = Aisles.answer config user pantry item
                    return! json (Codec.encodeAisleAnswer answer) next ctx
                | _ -> return! RequestErrors.BAD_REQUEST "Bad pantry" next ctx
        }

/// One page visit, from the browser that opened it.
///
/// No session required, and it cannot have one: the login page is the page
/// nobody signed in ever sees. The body is a section name, checked against
/// the fixed list in `Shared.Usage`, so the most anyone can do by posting here
/// all day is inflate one of its counters - not write new rows, new columns
/// or new tables into a database this app shares with two others.
let private pageview (config: Config) : HttpHandler =
    fun next ctx ->
        task {
            // The longest section name is well under this. Reading the body
            // to its end would let an unauthenticated request decide how much
            // memory to spend here; reading a mouthful cannot.
            let buffer = Array.zeroCreate<byte> 64
            let! read = ctx.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream = false)
            let section = Text.Encoding.UTF8.GetString(buffer, 0, read).Trim()

            if Shared.Usage.isSection section then
                Server.Usage.pageview config section
                return! Successful.NO_CONTENT next ctx
            else
                return! RequestErrors.BAD_REQUEST "Unknown section" next ctx
        }

/// What a tap on the app's Sync button saw when it didn't land as expected:
/// the statuses PowerSync reported around it. Logged and nothing more - it is
/// for reading after the fact, since an installed iPhone app has no console.
/// Signed in only, and read a bounded mouthful at a time, so it can't be used
/// to fill the log.
let private syncReport : HttpHandler =
    fun next ctx ->
        task {
            let user = (Auth.currentUser ctx).Value
            let buffer = Array.zeroCreate<byte> 8192
            let! read = ctx.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream = false)
            let report = Text.Encoding.UTF8.GetString(buffer, 0, read)
            let logger = ctx.GetLogger "Sync"
            logger.LogWarning("Sync report from {User}:\n{Report}", user.Id, report)
            return! Successful.NO_CONTENT next ctx
        }

/// Falls through (None) for anything it doesn't handle, so endpoint routing
/// (the MCP endpoint) gets a turn.
let handler (config: Config) : HttpHandler =
    choose
        [ GET >=> route Route.login >=> Auth.login config
          GET >=> route Route.logout >=> Auth.logout config
          GET >=> route Route.me >=> Auth.me
          GET >=> route Route.syncCredentials >=> Auth.requireUser >=> syncCredentials config
          POST >=> route Route.upload >=> Auth.requireUser >=> upload config
          GET >=> route Route.walmartStores >=> Auth.requireUser >=> walmartStores
          POST >=> route Route.aisles >=> Auth.requireUser >=> lookUpAisles config
          POST >=> route Route.syncReport >=> Auth.requireUser >=> syncReport
          POST >=> route Route.pageview >=> pageview config
          subRoute "/api" (RequestErrors.NOT_FOUND "Not found") ]
