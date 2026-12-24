module ShoppingListTests

open System
open Xunit
open Shared

[<Fact>]
let ``default name is G- plus zero-padded month and day`` () =
    Assert.Equal("G-0305", ShoppingList.defaultName (DateTime(2026, 3, 5)))
    Assert.Equal("G-1231", ShoppingList.defaultName (DateTime(2026, 12, 31)))

[<Theory>]
[<InlineData(0, "today")>]
[<InlineData(1, "yesterday")>]
[<InlineData(2, "2 days ago")>]
[<InlineData(40, "40 days ago")>]
let ``age counts calendar days`` (daysAgo: int, expected: string) =
    let today = DateTime(2026, 9, 19, 8, 0, 0)
    // Late the evening `daysAgo` days back: still that many calendar days.
    let created = today.AddDays(float -daysAgo).Date.AddHours 23.0
    Assert.Equal(expected, Created.age today created)

[<Fact>]
let ``a clock skewed into the future still reads today`` () =
    let today = DateTime(2026, 9, 19)
    Assert.Equal("today", Created.age today (today.AddDays 1.0))

[<Fact>]
let ``editing past the quantity and unit keeps them`` () =
    Assert.Equal(("2", "cups", "bread flour"), ShoppingItem.edit "2" "cups" "2 cups bread flour")
    Assert.Equal(("2", "", "eggs"), ShoppingItem.edit "2" "" " 2 eggs ")

[<Fact>]
let ``editing the quantity or unit takes the whole line as the name`` () =
    Assert.Equal(("", "", "3 cups flour"), ShoppingItem.edit "2" "cups" "3 cups flour")
    Assert.Equal(("", "", "2 cups"), ShoppingItem.edit "2" "cups" "2 cups")

[<Fact>]
let ``editing a plain item is just a rename`` () =
    Assert.Equal(("", "", "oat milk"), ShoppingItem.edit "" "" "oat milk")

/// The recipes behind a line, read off their Cooklang the way the shopping
/// list page derives them.
let private ingredientsOf (title: string, body: string) =
    title, Cooklang.ingredients (Cooklang.parse body).Recipe |> List.map (fun i -> i.Name)

let private focaccia = "Focaccia", "Mix @flour{500%g} with @water{350%g} and @salt{}."
let private pizza = "Pizza", "Knead @Flour{300%g} into a base."

[<Fact>]
let ``an ingredient names the recipes calling for it, whatever the case`` () =
    let recipes = [ focaccia; pizza ] |> List.map ingredientsOf
    Assert.Equal<string list>([ "Focaccia"; "Pizza" ], ShoppingItem.sources recipes "flour")
    Assert.Equal<string list>([ "Focaccia" ], ShoppingItem.sources recipes " Water ")
    Assert.Equal<string list>([], ShoppingItem.sources recipes "oat milk")

[<Fact>]
let ``taking the ingredient out of the recipe drops the recipe`` () =
    let without = [ "Focaccia", "Mix @water{350%g} and @salt{}." ] |> List.map ingredientsOf
    Assert.Equal<string list>([], ShoppingItem.sources without "flour")

[<Fact>]
let ``two recipes of the same name count once`` () =
    let recipes = [ focaccia; focaccia ] |> List.map ingredientsOf
    Assert.Equal<string list>([ "Focaccia" ], ShoppingItem.sources recipes "flour")

[<Fact>]
let ``a nameless line comes from nowhere`` () =
    Assert.Equal<string list>([], ShoppingItem.sources ([ focaccia ] |> List.map ingredientsOf) "  ")

/// The note the shopping list builds: who put the item there, then the
/// recipes calling for it.
let private itemNote (who: string option) (recipes: string list) =
    Note.text [ Note.addedBy who; Note.from recipes ]

[<Fact>]
let ``the recipes read as a parenthesis after the line`` () =
    Assert.Equal("", itemNote None [])
    Assert.Equal("(from Focaccia)", itemNote None [ "Focaccia" ])
    Assert.Equal("(from Focaccia, Pizza)", itemNote None [ "Focaccia"; "Pizza" ])

[<Fact>]
let ``who added it comes first, and stands alone when no recipe calls for it`` () =
    Assert.Equal("(Added by Joe)", itemNote (Some "Joe") [])
    Assert.Equal("(Added by Joe, from Focaccia, Pizza)", itemNote (Some "Joe") [ "Focaccia"; "Pizza" ])

[<Fact>]
let ``a nameless adder is no adder`` () =
    Assert.Equal("", itemNote (Some "  ") [])
    Assert.Equal("(from Focaccia)", itemNote (Some "") [ "Focaccia" ])

[<Fact>]
let ``a menu entry says who added it and whether the list covers it`` () =
    let entryNote who inList = Note.text [ Note.addedBy who; (if inList then "in shopping list" else "") ]
    Assert.Equal("(Added by Joe, in shopping list)", entryNote (Some "Joe") true)
    Assert.Equal("(Added by Joe)", entryNote (Some "Joe") false)
    Assert.Equal("(in shopping list)", entryNote None true)
    Assert.Equal("", entryNote None false)

[<Fact>]
let ``aisles go by number, and nowhere goes last`` () =
    Assert.Equal<string list>(
        [ "A9"; "A13"; "A25"; "AP6"; "G"; "" ],
        [ "A25"; ""; "G"; "A9"; "AP6"; "A13" ] |> List.sortBy Aisle.order
    )

[<Theory>]
[<InlineData(" ap 6 ", "AP6")>]
[<InlineData("aisle a12", "A12")>]
[<InlineData("  ", "")>]
[<InlineData("abcdefghijklmnop", "ABCDEFGHIJKL")>]
let ``a typed aisle is written like the store's`` (typed: string, expected: string) =
    Assert.Equal(expected, Aisle.clean typed)
