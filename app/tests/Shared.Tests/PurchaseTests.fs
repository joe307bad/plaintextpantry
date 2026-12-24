module PurchaseTests

open System
open Xunit
open Shared

[<Fact>]
let ``a list is named SL- plus zero-padded month and day`` () =
    Assert.Equal("SL-0305", Purchase.listName (DateTime(2026, 3, 5)))

[<Theory>]
[<InlineData("https://www.amazon.com/dp/B00004OCNS?ref=x", "https://www.amazon.com/dp/B00004OCNS?ref=x")>]
[<InlineData("  HTTPS://a.co/d/abc123 ", "HTTPS://a.co/d/abc123")>]
[<InlineData("OXO Whisk https://a.co/d/abc123", "https://a.co/d/abc123")>]
[<InlineData("amazon.com/dp/B00004OCNS", "https://amazon.com/dp/B00004OCNS")>]
let ``a link is found in what was pasted`` (pasted: string, expected: string) =
    Assert.Equal(Some expected, Purchase.link pasted)

[<Theory>]
[<InlineData("")>]
[<InlineData("milk")>]
[<InlineData("2.5")>]
[<InlineData("a new whisk")>]
[<InlineData("me@example.com")>]
[<InlineData("javascript:alert(1)")>]
[<InlineData("ftp://example.com/x")>]
[<InlineData("http://localhost/x")>]
[<InlineData("http://10.0.0.1/x")>]
[<InlineData("https://")>]
let ``anything else is not a link`` (pasted: string) =
    Assert.Equal(None, Purchase.link pasted)

[<Fact>]
let ``a row reads as its name, or its link until it has one`` () =
    Assert.Equal("Whisk", Purchase.label "Whisk" "https://a.co/d/1")
    Assert.Equal("a.co/d/1", Purchase.label "" "https://a.co/d/1")
    Assert.Equal("amazon.com", Purchase.host "https://www.Amazon.com/dp/1")

[<Theory>]
[<InlineData("9.99", "9.99")>]
[<InlineData("$1,844.85", "1844.85")>]
[<InlineData("1.844,85", "1844.85")>]
[<InlineData("1,200", "1200.00")>]
[<InlineData("12", "12.00")>]
[<InlineData("9.5", "9.50")>]
[<InlineData(".5", "0.50")>]
[<InlineData("", "")>]
[<InlineData("free", "")>]
let ``a typed price is stored as digits and a point`` (typed: string, stored: string) =
    Assert.Equal(stored, Purchase.price typed)

[<Fact>]
let ``money is grouped and carries its currency`` () =
    Assert.Equal("$0.05", Purchase.money "" 5L)
    Assert.Equal("$1,234,567.80", Purchase.money "USD" 123456780L)
    Assert.Equal("£999.00", Purchase.money "GBP" 99900L)
    Assert.Equal("CAD 12.00", Purchase.money "CAD" 1200L)

[<Fact>]
let ``a total skips what has no price and keeps currencies apart`` () =
    Assert.Equal("$0.00", Purchase.total [])
    Assert.Equal("$1,854.84", Purchase.total [ "9.99", "USD"; "1844.85", ""; "", "" ])
    Assert.Equal("$0.30", Purchase.total [ "0.10", "USD"; "0.20", "USD" ])
    Assert.Equal("$1.00 + £2.00", Purchase.total [ "1.00", "USD"; "2.00", "GBP" ])
