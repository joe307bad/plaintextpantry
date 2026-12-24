module ProductTests

open System.Net
open Xunit
open Server

let private is name price currency (p: Product.Product) =
    Assert.Equal<string option * string option * string option>((name, price, currency), (p.Name, p.Price, p.Currency))

[<Fact>]
let ``amazon: the price it would charge, not another on the page`` () =
    """<title>Amazon.com: Whisk : Home</title><input type="hidden" id="productTitle"/> <span class="a-offscreen">$29.95</span>
    <span id="productTitle" class="a-size-large">   Salt &amp; Pepper
      Whisk   </span>
    <input type="hidden" name="items[0.base][customerVisiblePrice][amount]" value="1844.85" id="x"/>
    <input type="hidden" name="items[0.base][customerVisiblePrice][currencyCode]" value="USD"/>"""
    |> Product.read "www.amazon.com"
    |> is (Some "Salt & Pepper Whisk") (Some "1844.85") (Some "USD")

[<Fact>]
let ``amazon: out of stock has a name and no price`` () =
    """<span id="productTitle">Echo Dot</span><span class="a-offscreen">$29.95</span>"""
    |> Product.read "www.amazon.co.uk"
    |> is (Some "Echo Dot") None None

[<Fact>]
let ``amazon: a robot check is not a product`` () =
    "<title>Amazon.com</title><p>Continue shopping</p>" |> Product.read "www.amazon.com" |> is None None None

[<Fact>]
let ``json-ld in a graph`` () =
    """<title>Shop</title><script type="application/ld+json">{ not json }</script>
    <script type="application/ld+json">{"@graph":[{"@type":"Organization","name":"Shop"},
      {"@type":"Product","name":"Kettle","offers":[{"@type":"Offer","price":165,"priceCurrency":"USD"}]}]}</script>"""
    |> Product.read "shop.example"
    |> is (Some "Kettle") (Some "165.00") (Some "USD")

[<Fact>]
let ``json-ld price range takes the low end`` () =
    """<script type='application/ld+json'>{"@type":["Product"],"name":"Pan","offers":{"lowPrice":"19.90","highPrice":"40","priceCurrency":"EUR"}}</script>"""
    |> Product.read "shop.example"
    |> is (Some "Pan") (Some "19.90") (Some "EUR")

[<Fact>]
let ``link-preview tags, whichever way round`` () =
    """<meta content="It's a Mug" property="og:title"><meta property='product:price:amount' content='1,012.50'>
    <meta property="product:price:currency" content="GBP">"""
    |> Product.read "shop.example"
    |> is (Some "It's a Mug") (Some "1012.50") (Some "GBP")

[<Fact>]
let ``failing everything, the title`` () =
    "<html><head><title> A  page </title>" |> Product.read "shop.example" |> is (Some "A page") None None

[<Theory>]
[<InlineData("127.0.0.1")>]
[<InlineData("10.1.2.3")>]
[<InlineData("172.18.0.2")>]
[<InlineData("192.168.1.1")>]
[<InlineData("169.254.169.254")>]
[<InlineData("100.64.0.1")>]
[<InlineData("0.0.0.0")>]
[<InlineData("224.0.0.1")>]
[<InlineData("255.255.255.255")>]
[<InlineData("::1")>]
[<InlineData("::")>]
[<InlineData("fd00:ec2::254")>]
[<InlineData("fe80::1")>]
[<InlineData("::ffff:10.0.0.1")>]
[<InlineData("64:ff9b::a00:1")>]
[<InlineData("2002:a00:1::")>]
let ``addresses in here are not public`` (address: string) =
    Assert.False(Product.isPublic (IPAddress.Parse address))

[<Theory>]
[<InlineData("1.1.1.1")>]
[<InlineData("172.32.0.1")>]
[<InlineData("::ffff:1.1.1.1")>]
[<InlineData("2606:4700:4700::1111")>]
let ``addresses out there are`` (address: string) =
    Assert.True(Product.isPublic (IPAddress.Parse address))

[<Theory>]
[<InlineData("http://127.0.0.1/")>]
[<InlineData("http://169.254.169.254/latest/meta-data/")>]
[<InlineData("http://localhost/")>]
[<InlineData("file:///etc/passwd")>]
[<InlineData("not a link")>]
let ``a link into the network is not opened`` (url: string) =
    task {
        let! product, _ = Product.lookUp url
        Assert.Equal(None, product)
    }

[<Theory>]
[<InlineData("https://www.amazon.com/dp/B00004OCNS", "amazon.US B00004OCNS")>]
[<InlineData("https://www.amazon.com/OXO-Whisk/dp/B00004OCNS/ref=sr_1_1?crid=x", "amazon.US B00004OCNS")>]
[<InlineData("https://amazon.com/gp/aw/d/b00004ocns?psc=1", "amazon.US B00004OCNS")>]
[<InlineData("https://www.amazon.com:443/gp/product/0735211299", "amazon.US 0735211299")>]
[<InlineData("https://www.amazon.co.uk/dp/B00004OCNS", "amazon.UK B00004OCNS")>]
[<InlineData("https://smile.amazon.de/dp/B00004OCNS", "amazon.DE B00004OCNS")>]
[<InlineData("https://www.walmart.com/ip/Great-Value-Milk/10450114?from=/search", "walmart 10450114")>]
[<InlineData("https://walmart.com/ip/10450114", "walmart 10450114")>]
[<InlineData("https://www.walmart.com/blocked?url=L2lwLzQ0MzkxNjA1&uuid=1&g=b", "walmart 44391605")>]
[<InlineData("https://www.walmart.com/blocked?url=!!", "")>]
[<InlineData("https://www.walmart.com/browse/food", "")>]
[<InlineData("https://walmrt.us/3abc", "")>]
[<InlineData("https://a.co/d/abc123", "")>]
[<InlineData("https://www.amazon.com/s?k=whisk", "")>]
[<InlineData("https://notamazon.com/dp/B00004OCNS", "")>]
[<InlineData("https://amazon.com.evil.example/dp/B00004OCNS", "")>]
let ``the id in a link`` (url: string, expected: string) =
    let found = Product.productId url |> Option.map (fun id -> let shop, product = Product.key id in $"{shop} {product}")
    Assert.Equal(expected, defaultArg found "")

[<Fact>]
let ``canopy: a product, priced and not`` () =
    """{"data":{"amazonProduct":{"title":"Whisk","price":{"symbol":"$","value":10,"currency":"USD","display":"$10.00"}}}}"""
    |> Product.readCanopy
    |> Option.get
    |> is (Some "Whisk") (Some "10.00") (Some "USD")

    """{"data":{"amazonProduct":{"title":"Whisk","price":null}}}"""
    |> Product.readCanopy
    |> Option.get
    |> is (Some "Whisk") None None

[<Theory>]
[<InlineData("""{"data":{"amazonProduct":null},"errors":[{"message":"x"}]}""")>]
[<InlineData("""{"data":null}""")>]
[<InlineData("[]")>]
[<InlineData("<html>")>]
let ``canopy: anything else is nothing`` (json: string) =
    Assert.Equal(None, Product.readCanopy json)

[<Fact>]
let ``walmart: a robot check is not a product`` () =
    "<title>Robot or human?</title>" |> Product.read "www.walmart.com" |> is None None None

[<Fact>]
let ``walmart: the name in the link`` () =
    Assert.Equal(Some "Great Value Milk 128 fl oz", Product.nameInLink "https://www.walmart.com/ip/Great-Value-Milk-128-fl-oz/10450114?x=1")
    Assert.Equal(None, Product.nameInLink "https://www.walmart.com/ip/10450114")
    Assert.Equal(None, Product.nameInLink "https://shop.example/ip/Mug/1")

[<Fact>]
let ``serpapi: a walmart product, priced and not`` () =
    """{"product_result":{"title":"Tajin","price_map":{"unit_price":0.498,"price":6.97,"currency":"USD"}}}"""
    |> Product.readSerpApi
    |> Option.get
    |> is (Some "Tajin") (Some "6.97") (Some "USD")

    """{"product_result":{"title":"Tajin","in_stock":false}}""" |> Product.readSerpApi |> Option.get |> is (Some "Tajin") None None
    Assert.Equal(None, Product.readSerpApi """{"error":"Invalid API key."}""")

[<Fact>]
let ``walmart search: the first result nobody paid for, sold by walmart`` () =
    let json results = """{"organic_results":[""" + String.concat "," results + "]}"
    let item id seller extra = $"""{{"us_item_id":"{id}","seller_name":"{seller}"{extra}}}"""
    let paid = item 1 "Walmart.com" ""","sponsored":true"""
    let other = item 2 "Somebody" ""
    let gone = item 3 "Walmart.com" ""","out_of_stock":true"""
    let good = item 4 "Walmart.com" ""","sponsored":false"""
    Assert.Equal(Some [ "4"; "3" ], Product.readWalmartSearch (json [ paid; other; gone; good ]))
    Assert.Equal(Some [ "3"; "1" ], Product.readWalmartSearch (json [ paid; other; gone ]))
    Assert.Equal(Some [ "1" ], Product.readWalmartSearch (json [ other; paid ]))
    Assert.Equal(Some [], Product.readWalmartSearch (json [ other ]))
    Assert.Equal(Some [], Product.readWalmartSearch """{"error":"Walmart hasn't returned any results for this query."}""")
    Assert.Equal(None, Product.readWalmartSearch "<html>")

[<Fact>]
let ``walmart aisle, given and not`` () =
    Assert.Equal(Some("Milk", "A25"), Product.readWalmartAisle """{"product_result":{"title":"Milk","pickup_option":{"aisle":"A25"}}}""")
    Assert.Equal(Some("Milk", ""), Product.readWalmartAisle """{"product_result":{"title":"Milk"}}""")
    Assert.Equal(None, Product.readWalmartAisle """{"error":"x"}""")

[<Fact>]
let ``stores by zip, by words, and only american`` () =
    let stores =
        Product.readWalmartStores
            """[{"store_id":"1","postal_code":"35007","address":"9085 Hwy 119"},
                {"store_id":"2","postal_code":"35010","address":"2643 Highway 280, Alexander City, AL 35010"},
                {"store_id":"3","postal_code":"94040","address":"600 Showers Dr, Mountain View, CA 94040"},
                {"store_id":"3","postal_code":"06920","address":"Eje 2, MX","country":"MX"}]"""

    let ids typed = Product.findStores stores typed |> List.map (fun s -> s.Id)
    Assert.Equal<string list>([ "2"; "1" ], ids "35011")
    Assert.Equal<string list>([ "3" ], ids "mountain view, ca")
    Assert.Equal<string list>([], ids "99999")
    Assert.Equal<string list>([], ids " ")
    Assert.Equal("9085 Hwy 119, 35007", (fst stores.Head).Address)
