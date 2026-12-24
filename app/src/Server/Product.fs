/// What a product link is a link to: opens the page and reads the name and
/// the price off it, for the shopping list.
///
/// The address is whatever somebody pasted, and it is this server that opens
/// it, from inside its own network - next to a metadata service, a database
/// and Keycloak. So connections are only ever made to public addresses,
/// checked on the address actually being connected to: that covers a name
/// that resolves somewhere private and a redirect to one alike.
///
/// Nothing but the BCL and Shared in here, so the tests can compile it in.
module Server.Product

open System
open System.Globalization
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks

/// Either half may be missing: a page can name a product it has no price for
/// (out of stock), which is still worth having.
type Product =
    { Name: string option
      /// "1844.85": digits and a point, whatever the page wrote.
      Price: string option
      /// ISO code, "USD".
      Currency: string option }

let private nothing = { Name = None; Price = None; Currency = None }

// ---------------------------------------------------------------------------
// Reading a page
// ---------------------------------------------------------------------------

/// Text as it reads on the page: entities decoded, runs of space collapsed.
let private text (html: string) =
    match Regex.Replace(WebUtility.HtmlDecode html, @"\s+", " ").Trim() with
    | "" -> None
    | s when s.Length > 300 -> Some(s.Substring(0, 300))
    | s -> Some s

/// A price as machines write them, so the point is always the decimal one.
let private price (value: string) =
    match Decimal.TryParse(value.Trim(), NumberStyles.AllowDecimalPoint ||| NumberStyles.AllowThousands, CultureInfo.InvariantCulture) with
    | true, amount when amount > 0m && amount < 1_000_000_000m -> Some(amount.ToString("0.00", CultureInfo.InvariantCulture))
    | _ -> None

let private currency (value: string) =
    match value.Trim().ToUpperInvariant() with
    | code when Regex.IsMatch(code, "^[A-Z]{3}$") -> Some code
    | _ -> None

let private attribute (name: string) (tag: string) =
    let m = Regex.Match(tag, $"""\s{name}\s*=\s*(?:"([^"]*)"|'([^']*)')""", RegexOptions.IgnoreCase)

    if m.Success then
        Some(WebUtility.HtmlDecode(m.Groups.[1].Value + m.Groups.[2].Value))
    else
        None

/// An Amazon page. It is covered in prices - other sellers, other products,
/// the struck-out one - and carries no metadata saying which is which, but
/// the form behind "Add to Cart" states what it would charge. No form (out of
/// stock) is no price, and no title is not a product page: that is what being
/// asked to prove you aren't a robot looks like.
let private amazon (html: string) =
    let field name =
        Regex.Matches(html, @"<input\b[^>]*>", RegexOptions.IgnoreCase)
        |> Seq.tryPick (fun m ->
            if attribute "name" m.Value = Some $"items[0.base][customerVisiblePrice][{name}]" then
                attribute "value" m.Value
            else
                None)

    { Name =
        Regex.Matches(html, """id="productTitle"[^>]*>([^<]+)<""")
        |> Seq.tryPick (fun m -> text m.Groups.[1].Value)
      Price = field "amount" |> Option.bind price
      Currency = field "currencyCode" |> Option.bind currency }

let rec private objects (e: JsonElement) : JsonElement seq =
    seq {
        match e.ValueKind with
        | JsonValueKind.Object ->
            yield e

            for p in e.EnumerateObject() do
                yield! objects p.Value
        | JsonValueKind.Array ->
            for x in e.EnumerateArray() do
                yield! objects x
        | _ -> ()
    }

let private property (name: string) (e: JsonElement) =
    match e.TryGetProperty name with
    | true, v ->
        match v.ValueKind with
        | JsonValueKind.String -> Some(v.GetString())
        | JsonValueKind.Number -> Some(v.GetRawText())
        | _ -> None
    | _ -> None

/// The schema.org description most shops put in the page for search engines.
let private jsonLd (html: string) =
    let isProduct (e: JsonElement) =
        match e.TryGetProperty "@type" with
        | true, t when t.ValueKind = JsonValueKind.String -> t.GetString() = "Product" || t.GetString() = "ProductGroup"
        | true, t when t.ValueKind = JsonValueKind.Array ->
            t.EnumerateArray() |> Seq.exists (fun x -> x.ValueKind = JsonValueKind.String && x.GetString() = "Product")
        | _ -> false

    let read (json: string) =
        try
            use doc = JsonDocument.Parse json

            objects doc.RootElement
            |> Seq.tryFind isProduct
            |> Option.map (fun product ->
                // The product's own offers; its variants' are inside it too.
                let offer =
                    objects product
                    |> Seq.tryPick (fun o ->
                        property "price" o
                        |> Option.orElse (property "lowPrice" o)
                        |> Option.bind price
                        |> Option.map (fun p -> p, property "priceCurrency" o |> Option.bind currency))

                { Name = property "name" product |> Option.bind text
                  Price = offer |> Option.map fst
                  Currency = offer |> Option.bind snd })
        with :? JsonException ->
            None

    Regex.Matches(html, @"<script\b[^>]*application/ld\+json[^>]*>(.*?)</script>", RegexOptions.IgnoreCase ||| RegexOptions.Singleline)
    |> Seq.tryPick (fun m -> read m.Groups.[1].Value)
    |> Option.defaultValue nothing

/// The tags a page carries for link previews, and failing those its title.
let private metaTags (html: string) =
    let tags =
        Regex.Matches(html, @"<meta\b[^>]*>", RegexOptions.IgnoreCase)
        |> Seq.choose (fun m ->
            match attribute "property" m.Value |> Option.orElse (attribute "name" m.Value), attribute "content" m.Value with
            | Some name, Some content -> Some(name.ToLowerInvariant(), content)
            | _ -> None)
        |> List.ofSeq

    let first names =
        names |> List.tryPick (fun name -> tags |> List.tryFind (fun (n, _) -> n = name) |> Option.map snd)

    let title =
        Regex.Match(html, @"<title\b[^>]*>([^<]*)<", RegexOptions.IgnoreCase).Groups.[1].Value

    { Name = first [ "og:title" ] |> Option.bind text |> Option.orElse (text title)
      Price = first [ "product:price:amount"; "og:price:amount" ] |> Option.bind price
      Currency = first [ "product:price:currency"; "og:price:currency" ] |> Option.bind currency }

/// What the page at `host` says it is selling.
let read (host: string) (html: string) : Product =
    if Regex.IsMatch(host, @"(^|\.)amazon\.[a-z.]+$", RegexOptions.IgnoreCase) then
        amazon html
    // A page there about a product says so in JSON-LD. The title of one that
    // doesn't is "Robot or human?", which is nothing to put on a list.
    elif Regex.IsMatch(host, @"(^|\.)walmart\.com$", RegexOptions.IgnoreCase) then
        jsonLd html
    else
        let ld = jsonLd html
        let meta = metaTags html

        // The price and its currency come from the same place, or a price
        // could end up wearing another's.
        let priced = if ld.Price.IsSome then ld else meta

        { Name = ld.Name |> Option.orElse meta.Name
          Price = priced.Price
          Currency = priced.Currency }

// ---------------------------------------------------------------------------
// The shops' own ids
// ---------------------------------------------------------------------------

/// A product as its shop files it. Every link to one carries this, however
/// long the rest of the link is.
type ProductId =
    /// The marketplace by Canopy's name for it ("US"), and the ASIN.
    | Amazon of marketplace: string * asin: string
    | Walmart of item: string

/// What a product is remembered under: the shop, and the id within it.
let key (id: ProductId) =
    match id with
    | Amazon(marketplace, asin) -> "amazon." + marketplace, asin
    | Walmart item -> "walmart", item

let private onWalmart (host: string) =
    Regex.IsMatch(host, @"(^|\.)walmart\.com$", RegexOptions.IgnoreCase)

/// Where a link was going. Walmart answers a server it doesn't like with a
/// redirect to /blocked, the page that was asked for tucked into it in base64.
let rec private destination (url: string) : Uri option =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, uri when onWalmart uri.Host && uri.AbsolutePath = "/blocked" ->
        let path = Regex.Match(uri.Query, "[?&]url=([^&]+)").Groups.[1].Value

        try
            let path = Uri.UnescapeDataString path |> Convert.FromBase64String |> Encoding.UTF8.GetString

            match Uri.TryCreate(Uri "https://www.walmart.com/", path) with
            | true, uri when uri.AbsolutePath <> "/blocked" -> destination uri.AbsoluteUri
            | _ -> None
        with :? FormatException ->
            None
    | true, uri -> Some uri
    | _ -> None

/// The id in a link. `None` for any other shop, for an Amazon marketplace
/// Canopy doesn't cover, and for a short link (a.co, walmrt.us), which has to
/// be followed to find out.
let productId (url: string) : ProductId option =
    match destination url with
    | None -> None
    | Some uri when onWalmart uri.Host ->
        let item = Regex.Match(uri.AbsolutePath, @"^/ip/(?:.*/)?(\d+)/?$")
        if item.Success then Some(Walmart item.Groups.[1].Value) else None
    | Some uri ->
        let shop = Regex.Match(uri.Host, @"(?:^|\.)amazon\.([a-z.]+)$", RegexOptions.IgnoreCase)

        let asin =
            Regex.Match(uri.AbsolutePath, @"/(?:dp|gp/product|gp/aw/d|product)/([A-Z0-9]{10})(?:/|$)", RegexOptions.IgnoreCase)

        let marketplace =
            match shop.Groups.[1].Value.ToLowerInvariant() with
            | "com" -> Some "US"
            | "co.uk" -> Some "UK"
            | "co.jp" -> Some "JP"
            | "com.au" -> Some "AU"
            | "com.mx" -> Some "MX"
            | "com.br" -> Some "BR"
            | "com.be" -> Some "BE"
            | "ca" | "de" | "fr" | "it" | "es" | "in" | "pl" | "ae" | "sg" | "nl" | "se" as country ->
                Some(country.ToUpperInvariant())
            | _ -> None

        match marketplace with
        | Some marketplace when asin.Success -> Some(Amazon(marketplace, asin.Groups.[1].Value.ToUpperInvariant()))
        | _ -> None

/// The name in a Walmart link, "/ip/Great-Value-Whole-Milk/10450114": not much,
/// but it needs nobody's permission to read.
let nameInLink (url: string) : string option =
    destination url
    |> Option.filter (fun uri -> onWalmart uri.Host)
    |> Option.bind (fun uri ->
        let slug = Regex.Match(uri.AbsolutePath, @"^/ip/([^/]+)/\d+/?$")
        if slug.Success then text ((Uri.UnescapeDataString slug.Groups.[1].Value).Replace('-', ' ')) else None)

/// A product out of a lookup service's JSON: the object at `path`, whose price
/// is an object called `priceName` - or missing, when there is none.
let private readService (path: string list) (priceName: string) (amountName: string) (json: string) : Product option =
    try
        use doc = JsonDocument.Parse json

        let into (e: JsonElement) (name: string) =
            if e.ValueKind <> JsonValueKind.Object then
                None
            else
                match e.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.Object -> Some v
                | _ -> None

        path
        |> List.fold (fun e name -> e |> Option.bind (fun e -> into e name)) (Some doc.RootElement)
        |> Option.bind (fun product ->
            property "title" product
            |> Option.bind text
            |> Option.map (fun title ->
                let cost = into product priceName
                let amount = cost |> Option.bind (property amountName) |> Option.bind price

                { Name = Some title
                  Price = amount
                  Currency = if amount.IsSome then cost |> Option.bind (property "currency") |> Option.bind currency else None }))
    with :? JsonException ->
        None

let private parsed (json: string) (read: JsonElement -> 'a option) : 'a option =
    try
        use doc = JsonDocument.Parse json
        if doc.RootElement.ValueKind = JsonValueKind.Object then read doc.RootElement else None
    with :? JsonException ->
        None

let private child (name: string) (kind: JsonValueKind) (e: JsonElement) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = kind -> Some v
    | _ -> None

/// The products a search of a store's shelves was likeliest about, two at
/// most, and none when it found nothing. The first few are whoever paid to be, and "garlic" is not
/// garlic powder, so the first that didn't, sold by Walmart itself.
let readWalmartSearch (json: string) : string list option =
    parsed json (fun root ->
        let results =
            match child "organic_results" JsonValueKind.Array root with
            | Some results -> results.EnumerateArray() |> Seq.filter (fun r -> r.ValueKind = JsonValueKind.Object) |> List.ofSeq
            | None -> []

        let isTrue (name: string) (r: JsonElement) = (child name JsonValueKind.True r).IsSome
        let ofWalmart r = property "seller_name" r = Some "Walmart.com"

        [ fun r -> ofWalmart r && not (isTrue "sponsored" r) && not (isTrue "out_of_stock" r)
          fun r -> ofWalmart r && not (isTrue "sponsored" r)
          ofWalmart ]
        |> List.collect (fun suits -> results |> List.filter suits |> List.choose (property "us_item_id"))
        |> List.distinct
        |> List.truncate 2
        |> Some)

/// A product's name, and the aisle the store has it in ("" when it isn't said).
let readWalmartAisle (json: string) : (string * string) option =
    parsed json (fun root ->
        child "product_result" JsonValueKind.Object root
        |> Option.map (fun product ->
            property "title" product |> Option.bind text |> Option.defaultValue "",
            child "pickup_option" JsonValueKind.Object product
            |> Option.bind (property "aisle")
            |> Option.bind text
            |> Option.filter (fun aisle -> aisle.Length <= 12)
            |> Option.defaultValue ""))

/// SerpApi's list of Walmarts, the American ones: the others are numbered
/// from the same numbers, so an id would no longer say which was meant.
let readWalmartStores (json: string) : (Shared.Store * string) list =
    try
        use doc = JsonDocument.Parse json

        [ for s in doc.RootElement.EnumerateArray() do
              match property "store_id" s, property "address" s, property "postal_code" s with
              | Some id, Some address, Some zip when (property "country" s |> Option.defaultValue "US") = "US" ->
                  let address = if address.Contains zip then address else $"{address}, {zip}"
                  yield { Shared.Store.Id = id; Shared.Store.Address = address }, zip
              | _ -> () ]
        |> List.distinctBy (fun (s, _) -> s.Id)
    with :? JsonException ->
        []

/// The stores somebody means: nearest by number to a ZIP code, which is
/// roughly nearest, or with every word typed in the address.
let findStores (stores: (Shared.Store * string) list) (typed: string) : Shared.Store list =
    let typed = typed.Trim()

    if Regex.IsMatch(typed, "^[0-9]{5}$") then
        stores
        |> List.filter (fun (_, zip) -> zip.Length = 5 && zip.[..2] = typed.[..2] && Seq.forall Char.IsAsciiDigit zip)
        |> List.sortBy (fun (_, zip) -> abs (int zip - int typed))
        |> List.truncate 10
        |> List.map fst
    else
        let words = typed.ToLowerInvariant().Split([| ' '; ',' |], StringSplitOptions.RemoveEmptyEntries)

        if words.Length = 0 then
            []
        else
            stores
            |> List.filter (fun (s, _) ->
                let address = s.Address.ToLowerInvariant()
                words |> Array.forall address.Contains)
            |> List.truncate 10
            |> List.map fst

let readCanopy = readService [ "data"; "amazonProduct" ] "price" "value"
let readSerpApi = readService [ "product_result" ] "price_map" "price"

// ---------------------------------------------------------------------------
// Opening it
// ---------------------------------------------------------------------------

/// Whether an address is out on the internet, rather than this machine, its
/// network, or a cloud host's metadata service (169.254.169.254).
let rec isPublic (address: IPAddress) =
    let b = address.GetAddressBytes()

    if address.IsIPv4MappedToIPv6 then
        isPublic (address.MapToIPv4())
    elif address.AddressFamily = AddressFamily.InterNetwork then
        match int b.[0], int b.[1], int b.[2] with
        | (0 | 10 | 127), _, _
        | 169, 254, _
        | 192, 168, _
        | 192, 0, (0 | 2)
        | 198, (18 | 19), _
        | 198, 51, 100
        | 203, 0, 113 -> false
        | 172, x, _ when x >= 16 && x <= 31 -> false
        | 100, x, _ when x >= 64 && x <= 127 -> false
        | x, _, _ -> x < 224
    else
        // Global unicast is 2000::/3. Left out of it: Teredo (2001::/32) and
        // 6to4 (2002::/16), which carry an IPv4 address inside them, and the
        // documentation range.
        let starts (prefix: byte list) = List.forall2 (=) prefix (List.ofArray b.[.. prefix.Length - 1])

        b.[0] &&& 0xE0uy = 0x20uy
        && not (starts [ 0x20uy; 0x01uy; 0uy; 0uy ])
        && not (starts [ 0x20uy; 0x01uy; 0x0Duy; 0xB8uy ])
        && not (starts [ 0x20uy; 0x02uy ])

let private connect (context: SocketsHttpConnectionContext) (cancel: CancellationToken) : Task<Stream> =
    task {
        let endpoint = context.DnsEndPoint

        if endpoint.Port <> 80 && endpoint.Port <> 443 then
            raise (HttpRequestException $"port {endpoint.Port} is not a web page's")

        let! addresses = Dns.GetHostAddressesAsync(endpoint.Host, cancel)
        let addresses = addresses |> Array.filter isPublic

        if addresses.Length = 0 then
            raise (HttpRequestException "not a public address")

        // By address, not by name, so what was checked is what is connected to.
        let socket = new Socket(SocketType.Stream, ProtocolType.Tcp, NoDelay = true)

        try
            do! socket.ConnectAsync(addresses, endpoint.Port, cancel)
            return new NetworkStream(socket, ownsSocket = true) :> Stream
        with e ->
            socket.Dispose()
            return raise e
    }

let private http =
    let handler =
        new SocketsHttpHandler(
            ConnectCallback = (fun context cancel -> ValueTask<Stream>(connect context cancel)),
            // A proxy would do the connecting, and the check with it.
            UseProxy = false,
            UseCookies = false,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.All
        )

    let client = new HttpClient(handler, Timeout = TimeSpan.FromSeconds 60.)
    let header (name: string) (value: string) = client.DefaultRequestHeaders.TryAddWithoutValidation(name, value) |> ignore
    header "User-Agent" "Mozilla/5.0 (compatible; ProductLookup/1.0)"
    header "Accept" "text/html,application/xhtml+xml"
    header "Accept-Language" "en-US,en;q=0.9"
    client

/// The most of a page to read, unzipped. Amazon's run to about half a megabyte.
let private maxBytes = 4 * 1024 * 1024

let private readPage (response: HttpResponseMessage) (cancel: CancellationToken) =
    task {
        use! stream = response.Content.ReadAsStreamAsync cancel
        use page = new MemoryStream()
        let buffer = Array.zeroCreate<byte> 65536
        let mutable reading = true

        while reading do
            let! n = stream.ReadAsync(Memory buffer, cancel)
            page.Write(buffer, 0, n)
            reading <- n > 0 && page.Length < int64 maxBytes

        let encoding =
            try
                match response.Content.Headers.ContentType with
                | null -> Encoding.UTF8
                | t when String.IsNullOrEmpty t.CharSet -> Encoding.UTF8
                | t -> Encoding.GetEncoding(t.CharSet.Trim '"')
            with :? ArgumentException ->
                Encoding.UTF8

        return encoding.GetString(page.GetBuffer(), 0, int page.Length)
    }

/// How many pages are open at once, across everybody.
let private turns = new SemaphoreSlim(4)

/// And how many a service that sells lookups is asked at once. It takes its
/// time over each - two seconds, or ten - but not over several together.
let private paidTurns = new SemaphoreSlim(8)

/// One GET, in turn: where it ended up after redirects, the status, and the
/// body if it was a success. `None` when nothing answered. Never throws.
let private getWithin (turns: SemaphoreSlim) (seconds: float) (url: string) (headers: (string * string) list) : Task<(Uri * int * string option) option> =
    task {
        do! turns.WaitAsync()

        try
            try
                match Uri.TryCreate(url, UriKind.Absolute) with
                | true, uri when uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps ->
                    // HttpClient's own timeout stops at the headers.
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds seconds)
                    use request = new HttpRequestMessage(HttpMethod.Get, uri)

                    for name, value in headers do
                        request.Headers.TryAddWithoutValidation(name, value) |> ignore

                    use! response = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    let landed = response.RequestMessage.RequestUri

                    if response.IsSuccessStatusCode then
                        let! body = readPage response timeout.Token
                        return Some(landed, int response.StatusCode, Some body)
                    else
                        eprintfn "product: %s answered %d" landed.Host (int response.StatusCode)
                        return Some(landed, int response.StatusCode, None)
                | _ -> return None
            with e ->
                eprintfn "product: lookup failed: %s" e.Message
                return None
        finally
            turns.Release() |> ignore
    }

let private get = getWithin turns 20.

/// The product a link points at, `None` when the page couldn't be opened or
/// didn't say, and the address it led to - which is how a short link's Amazon
/// id is found, even when Amazon then wouldn't show the page.
let lookUp (url: string) : Task<Product option * string> =
    task {
        match! get url [] with
        | None -> return None, url
        | Some(landed, _, None) -> return None, landed.AbsoluteUri
        | Some(landed, _, Some html) ->
            let product = read landed.Host html

            if product.Name.IsNone && product.Price.IsNone then
                eprintfn "product: %s sent a page with no product on it (a robot check?)" landed.Host
                return None, landed.AbsoluteUri
            else
                return Some product, landed.AbsoluteUri
    }

/// The same product from a service that sells lookups, for the shops that turn
/// servers away: Amazon does it to the big clouds, this one's included, and
/// Walmart to everybody. Canopy (canopyapi.co) knows Amazon, SerpApi
/// (serpapi.com) Walmart. All either is told is the product's id.
///
/// Every call may cost money: only ever make one that `Db.claimLookup` has
/// allowed. Also returns the status answered, 0 for no answer at all.
let lookUpService (canopyKey: string) (serpApiKey: string) (id: ProductId) : Task<Product option * int> =
    task {
        let request =
            match id with
            | Amazon(marketplace, asin) when canopyKey <> "" ->
                Some(
                    $"https://rest.canopyapi.co/api/amazon/product?asin={asin}&domain={marketplace}",
                    [ "API-KEY", canopyKey; "Accept", "application/json" ],
                    readCanopy
                )
            | Walmart item when serpApiKey <> "" ->
                Some(
                    $"https://serpapi.com/search.json?engine=walmart_product&product_id={item}&api_key={Uri.EscapeDataString serpApiKey}",
                    [ "Accept", "application/json" ],
                    readSerpApi
                )
            | _ -> None

        match request with
        | None -> return None, 0
        | Some(url, headers, read) ->
            match! get url headers with
            | Some(_, status, Some json) ->
                let product = read json
                if product.IsNone then eprintfn "product: the service had nothing on %A" id
                return product, status
            | Some(_, status, None) -> return None, status
            | None -> return None, 0
    }

let private askSerpApi (query: string) (key: string) (read: string -> 'a option) : Task<'a option * int> =
    task {
        match! getWithin paidTurns 45. $"https://serpapi.com/search.json?{query}&api_key={Uri.EscapeDataString key}" [ "Accept", "application/json" ] with
        | Some(_, status, Some json) -> return read json, status
        | Some(_, status, None) -> return None, status
        | None -> return None, 0
    }

/// The ids of the products a word may stand for at a store, likeliest first. Paid for, like
/// `lookUpService`, and so is `walmartAisle`.
let searchWalmart (key: string) (store: string) (item: string) =
    askSerpApi $"engine=walmart&query={Uri.EscapeDataString item}&store_id={Uri.EscapeDataString store}" key readWalmartSearch

let walmartAisle (key: string) (store: string) (product: string) =
    askSerpApi
        $"engine=walmart_product&product_id={Uri.EscapeDataString product}&store_id={Uri.EscapeDataString store}"
        key
        readWalmartAisle

let mutable private stores: (DateTime * (Shared.Store * string) list) option = None

/// Every Walmart, kept for a week. The list is free, and needs no key.
let walmartStores () : Task<(Shared.Store * string) list> =
    task {
        match stores with
        | Some(at, known) when DateTime.UtcNow - at < TimeSpan.FromDays 7. -> return known
        | _ ->
            match! get "https://serpapi.com/walmart-stores.json" [ "Accept", "application/json" ] with
            | Some(_, _, Some json) when not (readWalmartStores json).IsEmpty ->
                let found = readWalmartStores json
                stores <- Some(DateTime.UtcNow, found)
                return found
            // An old list is as good as a new one, near enough.
            | _ -> return stores |> Option.map snd |> Option.defaultValue []
    }
