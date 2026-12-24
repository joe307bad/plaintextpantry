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

    let client = new HttpClient(handler, Timeout = TimeSpan.FromSeconds 20.)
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

/// The product a link points at; `None` when the page couldn't be opened or
/// didn't say. Never throws.
let lookUp (url: string) : Task<Product option> =
    task {
        do! turns.WaitAsync()

        try
            try
                match Uri.TryCreate(url, UriKind.Absolute) with
                | true, uri when uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps ->
                    // HttpClient's own timeout stops at the headers.
                    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                    use! response = http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)

                    if response.IsSuccessStatusCode then
                        let! html = readPage response timeout.Token
                        let product = read response.RequestMessage.RequestUri.Host html
                        return (if product.Name.IsNone && product.Price.IsNone then None else Some product)
                    else
                        eprintfn "product: %s answered %d" uri.Host (int response.StatusCode)
                        return None
                | _ -> return None
            with e ->
                eprintfn "product: lookup failed: %s" e.Message
                return None
        finally
            turns.Release() |> ignore
    }
