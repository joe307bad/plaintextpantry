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
        let! product = Product.lookUp url
        Assert.Equal(None, product)
    }
