# Type metadata

Code can look at a type's shape while it compiles: its name, its fields and the attributes written on them. A loop over a type's fields is written once and works for every record, so saving, loading, comparing, printing or editing a record doesn't need a line of code per field.

## `typeOf`

`typeOf(T)` describes a type. Its `name` is the type's name as a string, and `fields.length` counts its fields:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	name: str
	health: i32
	speed: f32
}

main: fun
{
	printLine("{typeOf(Player).name} has {typeOf(Player).fields.length} fields")
}
```

```output
Player has 3 fields
```

The description only exists while compiling. Its parts can be read anywhere, but the description itself can't be stored or passed on:

```celvi error
~ mod example
~
~ Player: rec
~ {
~ 	health: i32
~ }
~
main: fun
{
	val info = typeOf(Player)
}
```

```errors
Cannot use 'typeOf[Player]' at run time
```

In a generic function, `typeOf(T)` describes whatever type `T` stands for in each compiled copy, so `typeOf(T).name` is `"Player"` in one copy and `"Box[i32]"` in another.

## Looping over fields

A `for` loop over `typeOf(T).fields` runs once for each field, in the order they're declared. `field.name` is the field's name, and `for field, i in` also gives its position:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	name: str
	health: i32
	speed: f32
}

main: fun
{
	for field, i in typeOf(Player).fields
		printLine("{i}: {field.name}")
}
```

```output
0: name
1: health
2: speed
```

The compiler writes the loop's body out once per field. `break`, `cont` and `ret` work as in any loop, and labels work too.

Like the description, `field` itself only exists while compiling: it can't be stored, passed on or used in a lambda.

## Reaching a field

`field.of(value)` is that field of `value`. Each field can have a different type, so the loop's body is checked once, without knowing which type it has. To use the field, ask whether its type implements a trait:

```celvi
~ mod example
~
~ use std.io.printLine
~
Show: trait
{
	show: fun(self) -> str
}

i32: impl Show
{
	show: fun(self) -> str => "a number"
}

str: impl Show
{
	show: fun(self) -> str => "some text"
}

Player: rec
{
	name: str
	health: i32
	speed: f32
}

main: fun
{
	val player = Player("Ada", 100, 2.5)
	for field in typeOf(Player).fields
	{
		if field.of(player) is Show shown
			printLine("{field.name} is {shown.show()}")
		else
			printLine("{field.name} can't be shown")
	}
}
```

```output
name is some text
health is a number
speed can't be shown
```

Inside the `if`, `shown` is the field, known to implement `Show`. A field whose type doesn't implement the trait skips that branch, so `speed` takes the `else`. Without the test, the field's type has no members at all:

```celvi error
~ mod example
~
~ use std.io.printLine
~
Point: rec
{
	x: i32
	y: i32
}

main: fun
{
	val point = Point(1, 2)
	for field in typeOf(Point).fields
		printLine("{field.of(point)}")
}
```

```errors
'field.type' doesn't implement 'Display'
```

The test also holds for the rest of the `if`: there, the field of any value is known to implement the trait. That's how two values are compared field by field:

```celvi
~ mod example
~
~ use std.io.printLine
~
Same: trait req copy
{
	same: fun(self, other: Self) -> bool
}

i32: impl Same
{
	same: fun(self, other: i32) -> bool => self == other
}

Point: rec
{
	x: i32
	y: i32
}

equal[T]: fun(left: T, right: T) -> bool
{
	for field in typeOf(T).fields
	{
		if field.of(left) is Same value
		{
			if !value.same(field.of(right))
				ret false
		}
	}

	ret true
}

main: fun
{
	printLine("{equal(Point(1, 2), Point(1, 2))} {equal(Point(1, 2), Point(1, 3))}")
}
```

```output
true false
```

`field.of` takes the value or a pointer to it, and the field follows the same rules as a field written by name.

## Changing fields

`field.of(value)` is read-only, since some fields can't be changed where the loop is. `field.isWritable` tests whether this one can. Wherever the test is known to have passed, `field.of(value)` can be changed, and `is Zero @zero` gives a pointer that changes the field, as with [trait objects](trait-objects.md#testing-the-type). A `pvt set` field can be read anywhere, but changed only by its type, so `clear` skips it:

```celvi
~ mod example
~
~ use std.io.printLine
~
Zero: trait
{
	zero: fun(mut self)
}

i32: impl Zero
{
	zero: fun(mut self)
	{
		self = 0
	}
}

Player: rec
{
	health: i32
	gold: pvt set i32

	filled: fun -> Player => Player(5, 9)
}

clear[T]: fun(value: ptr[T])
{
	for field in typeOf(T).fields
	{
		if field.isWritable && field.of(*value) is Zero @zero
			zero.zero()
	}
}

main: fun
{
	var player = Player.filled()
	clear(@player)
	printLine("{player.health} {player.gold}")
}
```

```output
0 9
```

A test is known to have passed by the same rules as the bindings of [`is`](language/is.md#scope-of-bindings): in the body of its `if`, after `&&`, in the `else` of a test under `!`, and in the rest of a block after an `if` that leaves. `if !field.isWritable cont` at the top of a loop makes every field of the rest of the body changeable.

A field passed on by value would be moved out of its value, which is an error unless its type is known to copy. `Same` above requires `copy`, so inside `is Same`, `field.of(right)` is copied. Changing a field without the test is an error too:

```celvi error
~ mod example
~
Point: rec
{
	x: i32
	y: i32
}

copy[T]: fun(target: ptr[T], source: T)
{
	for field in typeOf(T).fields
		field.of(*target) = field.of(source)
}
~
~ main: fun
~ {
~ }
```

```errors
Cannot change 'field.of(*target)'
Cannot move values out of 'T'
```

## Testing constraints

A type or a description followed by `:` and [constraints](language/constraints.md) tests whether the type meets them, written as after a type parameter's `:`. Where a test on `field.type` is known to have passed, the field's type meets the constraints, so inside `field.type: copy`, `field.of(value)` is copied:

```celvi
~ mod example
~
~ use std.io.printLine
~
Log: own rec
{
	count: i32
}

Settings: own rec
{
	volume: i32
	log: Log
	speed: f32
}

copyValues[T]: fun(target: ptr[T], source: imm[T])
{
	for field in typeOf(T).fields
	{
		if field.isWritable && field.type: copy
			field.of(*target) = field.of(*source)
	}
}

main: fun
{
	var current = Settings(1, Log(7), 1.5)
	val saved = Settings(9, Log(3), 2)
	copyValues(@current, @saved)
	printLine("{current.volume} {current.log.count} {current.speed}")
}
```

```output
9 7 2
```

Anything that can follow a type parameter's `:` can follow the colon, such as `copy + default`, `new(i32)`, `enum(u8)`, a trait or `const Hash`. A test on `T` itself works the same way: where it's known to have passed, every `T` meets the constraints, including values declared before the test:

```celvi
~ mod example
~
~ use std.io.printLine
~
Log: own rec
{
	count: i32
}

read[T]: fun(value: imm[T], fallback: T) -> T
{
	if T: copy
		ret *value

	ret fallback
}

main: fun
{
	val number = 7
	val log = Log(1)
	printLine("{read(@number, 0)} {read(@log, Log(2)).count}")
}
```

```output
7 2
```

`!` before a constraint tests that the type doesn't meet it. A function can use that to leave first, and `T` meets the constraint in the lines after it:

```celvi
~ mod example
~
~ use std.fmt.Display
~ use std.io.printLine
~
Point: rec
{
	x: i32
	y: i32
}

show[T]: fun(value: imm[T])
{
	if T: !Display
	{
		printLine("no text")
		ret
	}

	printLine("{*value}")
}

main: fun
{
	val number = 7
	val point = Point(1, 2)
	show(@number)
	show(@point)
}
```

```output
7
no text
```

Each `!` covers one constraint, so `T: !copy + Display` holds for a type that can't be copied and has a `Display`.

A record or enum can follow the colon too. `C: Box[V]` holds when `C` is some `Box`, and where it holds, `C` is that `Box`. In a test's brackets, a name that doesn't name anything else declares a type parameter, as it does in a [bound](language/type-parameters.md#parameters-declared-in-bounds), and takes the type found there. Here `V` is the type each `Box` holds:

```celvi
~ mod example
~
~ use std.fmt.Display
~ use std.io.printLine
~
Box[T]: rec
{
	value: T
}

Inventory: rec
{
	gold: Box[i32]
	title: Box[str]
	weight: f32
}

unbox[T]: fun(value: imm[T])
{
	for field in typeOf(T).fields
	{
		if field.type: Box[V: copy + Display]
		{
			val held: V = field.of(*value).value
			printLine("{field.name}: {held}")
		}
	}
}

main: fun
{
	val inventory = Inventory(Box[i32](40), Box[str]("Satchel"), 2.5)
	unbox(@inventory)
}
```

```output
gold: 40
title: Satchel
```

A declared name can take constraints, such as `V: Display`, and exists only where the test is known to have passed. A name that already names a type tests for that type, and `_` matches any argument without naming it, with or without constraints, as in `_: Display`. A declared name that's never used is a warning, which catches a misspelled type, as in `Visit[Statment, R]`. The same works for traits, as in `T: Iterator[Item]` or `field.of(value) is Iterator[Item] items`, where `Item` is the type the implementation gives.

## Traits that loop over `Self`

A trait's default can loop over the fields of `Self`. A record that implements the trait without giving the member gets the default, so one word in the record's declaration is all it takes:

```celvi
~ mod example
~
~ use std.io.print
~ use std.io.printLine
~
Describe: trait
{
	describe: fun(self)
	{
		print("{typeOf(Self).name}(")
		for field, i in typeOf(Self).fields
		{
			if i > 0
				print(", ")

			print("{field.name}: ")
			if field.of(self) is Describe value
				value.describe()
			else
				print("?")
		}

		print(")")
	}
}

i32: impl Describe
{
	describe: fun(self) => print("{self}")
}

f32: impl Describe
{
	describe: fun(self) => print("{self}")
}

Vec2: rec impl Describe
{
	x: f32
	y: f32
}

Player: rec impl Describe
{
	health: i32
	position: Vec2
}

main: fun
{
	Player(100, Vec2(1.5, 2)).describe()
	printLine("")
}
```

```output
Player(health: 100, position: Vec2(x: 1.5, y: 2))
```

`i32` and `f32` give their own `describe`, while `Vec2` and `Player` take the default.

## Attributes

An attribute attaches a value to a field, a type or an enum case. It's written on its own line before the declaration, after `#`, and it's any record or enum value that can be a constant:

```celvi
~ mod example
~
~ use std.io.printLine
~
Range: rec
{
	low: f32
	high: f32
}

Hidden: rec

Player: rec
{
	#Range(0, 100)
	health: i32

	#Hidden
	cooldown: f32
	speed: f32
}

main: fun
{
	for field in typeOf(Player).fields
	{
		if field is #Hidden
			cont

		if field is #Range range
			printLine("{field.name} from {range.low} to {range.high}")
		else
			printLine(field.name)
	}
}
```

```output
health from 0 to 100
speed
```

`field is #Range range` tests for a `Range` on the field and names its value, read-only. `field is #Hidden` only tests. A record with no fields, such as `Hidden`, is written without parentheses.

The compiler knows nothing about these records. `Range` and `Hidden` are ordinary declarations, and the code that reads them decides what they mean.

Each attribute is a constant, worked out once where it's written. A declaration takes one attribute of each type:

```celvi error
~ mod example
~
Range: rec
{
	low: f32
	high: f32
}

Token: own rec
{
	id: i32
}

limit: var f32 = 3

Player: rec
{
	#Range(0, 100)
	#Range(1, 2)
	health: i32

	#Token(1)
	#Range(limit, 10)
	speed: f32
}

main: fun
{
}
```

```errors
'Range' is given more than once
'Range' is given more than once
Cannot use 'own' types as attributes
Attributes must be constants
```

### On types

An attribute before a record or an enum belongs to the type. `T is #Attribute name` reads it, and `field.type` is a field's type, so a loop can read the attributes of each field's type too:

```celvi
~ mod example
~
~ use std.io.printLine
~
SaveName: rec
{
	text: str
}

#SaveName("hero")
Player: rec
{
	health: i32
}

Score: rec
{
	value: i32
}

Game: rec
{
	player: Player
	score: Score
}

savedName[T]: fun -> str
{
	if T is #SaveName name
		ret name.text

	ret typeOf(T).name
}

main: fun
{
	printLine("{savedName[Player]()} {savedName[Score]()}")
	for field in typeOf(Game).fields
	{
		if field.type is #SaveName name
			printLine("{field.name} is saved as {name.text}")
		else
			printLine("{field.name} is a {typeOf(field.type).name}")
	}
}
```

```output
hero Score
player is saved as hero
score is a Score
```

`field.type` is the field's type, wherever a type goes, and `typeOf(field.type)` describes it like any other type, fields included, so loops over fields can nest. Passing it to a generic function reaches fields at any depth:

```celvi
~ mod example
~
~ use std.io.printLine
~
Inner: rec
{
	a: i32
	b: i64
}

Middle: rec
{
	inner: Inner
	c: i32
}

leaves[T]: fun(value: imm[T], depth: i32)
{
	for field in typeOf(T).fields
	{
		if field.type == i32 || field.type == i64
			printLine("{depth} {field.name}")
		else
			leaves[field.type](@field.of(*value), depth + 1)
	}
}

main: fun
{
	val middle = Middle()
	leaves[Middle](@middle, 0)
}
```

```output
1 a
1 b
0 c
```

It works in declarations, as in `val copy: field.type = field.of(value)`, and for a trait's static functions, as in `Numeric(field.type).zero()` once `field.type: Numeric` is known.

### Lists of values

A declaration takes one attribute of each type, so an attribute that holds several values points at them. A pointer in a constant points at data stored once in the program ([Pointers in constants](language/const.md#pointers-in-constants)), and a `View` converts from a pointer to an array:

```celvi
~ mod example
~
~ use std.View
~ use std.io.printLine
~
Choices: rec
{
	names: View[str]
}

Settings: rec
{
	#Choices(@["low", "medium", "high"])
	quality: i32

	#Choices(@["off", "on"])
	shadows: i32
}

main: fun
{
	for field in typeOf(Settings).fields
	{
		if field is #Choices choices
		{
			for name in choices.names
				printLine("{field.name}: {name}")
		}
	}
}
```

```output
quality: low
quality: medium
quality: high
shadows: off
shadows: on
```

### Generic attributes

An attribute can be generic. A test names its arguments the way a constraint test does: a name that doesn't name anything else declares a type parameter, which is the attribute's argument wherever the test is known to have passed. This lets one loop read attributes whose arguments differ from method to method:

```celvi
~ mod example
~
~ use std.View
~ use std.io.printLine
~
Cases[C]: rec
{
	items: View[C]
}

Pair: rec
{
	left: i32
	right: i32
}

MathTests: rec
{
	#Cases(@[Pair(1, 2), Pair(2, 3)])
	adds: fun(self, pair: Pair)
	{
		printLine("{pair.left} + {pair.right} = {pair.left + pair.right}")
	}

	#Cases(@[1, 4, 9])
	squares: fun(self, n: i32)
	{
		printLine("{n} squared is {n * n}")
	}
}

run[T: default]: fun
{
	var tests = T()
	for method in typeOf(T).methods
	{
		if method is #Cases[C: copy] cases && method.type: fun[C]
		{
			for case in cases.items
				method.of(tests)(case)
		}
	}
}

main: fun
{
	run[MathTests]()
}
```

```output
1 + 2 = 3
2 + 3 = 5
1 squared is 1
4 squared is 16
9 squared is 81
```

`C` is `Pair` for `adds` and `i32` for `squares`. The test holds only when `C` copies, since reading a `View` copies its items, and `method.type: fun[C]` holds only when the method takes one `C`. A name that already names a type tests for that exact argument, and `_` matches any argument, as in `method is #Cases[_] cases`.

## Enum cases

A loop over `typeOf(E).cases` runs once for each case of an enum, in declaration order. `case.name` is the case's name, `case.value` is the case itself, and attributes written before a case are read with `case is #Attribute name`:

```celvi
~ mod example
~
~ use std.io.printLine
~
Legacy: rec
{
	name: str
}

Color: enum
{
	red

	#Legacy("verde")
	green
	blue
}

caseName[E: enum]: fun(value: E) -> str
{
	for case in typeOf(E).cases
	{
		if value == case.value
			ret case.name
	}

	ret "none"
}

main: fun
{
	printLine("{caseName(Color.green)}")
	for case in typeOf(Color).cases
	{
		if case is #Legacy legacy
			printLine("{case.name} was {legacy.name}")
	}
}
```

```output
green
green was verde
```

Types other than enums have no cases, so the loop doesn't run.

### Payloads

A case's payload is listed like the fields of a record. `value is case` tests whether a value is that case, and where the test is known to have passed, a loop over `case.fields` reaches the payload with `field.of(value)`:

```celvi
~ mod example
~
~ use std.fmt.Display
~ use std.io.printLine
~
Shape: enum
{
	empty
	circle(radius: f64)
	rect(width: f64, height: f64)
}

describe[E]: fun(value: E)
{
	for case in typeOf(E).cases
	{
		if value is !case
			cont

		printLine(case.name)
		for field in case.fields
		{
			if field.of(value) is Display shown
				printLine("  {field.name} = {shown}")
		}
	}
}

main: fun
{
	describe(Shape.rect(2.5, 4))
	describe(Shape.empty)
}
```

```output
rect
  width = 2.5
  height = 4
empty
```

`case.value` is the case with each payload value set to its default, so it needs every payload type to have one. `case.hasDefault` tests that; for an enum without payloads, a concrete one or a type parameter with the [`enum`](generics.md#enum) constraint, `case.value` needs no test. A variable that starts as `case.value` is known to be that case, so its payload can be filled in:

```celvi
~ mod example
~
~ use std.io.printLine
~
Shape: enum
{
	empty
	circle(radius: f64)
	rect(width: f64, height: f64)
}

Fill: trait
{
	fill: fun(mut self, size: f64)
}

f64: impl Fill
{
	fill: fun(mut self, size: f64)
	{
		self = size
	}
}

make[E]: fun(name: str, size: f64, target: ptr[E])
{
	for case in typeOf(E).cases
	{
		if case.name == name && case.hasDefault
		{
			var result = case.value
			for field in case.fields
			{
				if field.isWritable && field.of(result) is Fill @slot
					slot.fill(size)
			}

			*target = result
		}
	}
}

main: fun
{
	var shape = Shape.empty
	make("rect", 3, @shape)
	if shape is rect(val width, val height)
		printLine("{width} by {height}")
}
```

```output
3 by 3
```

## Matching

`match` takes a field, a case or a type description, with attribute types as arms, and a field's value, with traits as arms. The first arm that holds runs, and a `match` expression needs an `else`:

```celvi
~ mod example
~
~ use std.io.printLine
~
Hidden: rec

Range: rec
{
	low: i32
	high: i32
}

Player: rec
{
	#Hidden
	id: i32

	#Range(0, 10)
	speed: i32

	name: str
}

main: fun
{
	for field in typeOf(Player).fields
	{
		match field
		{
			#Hidden => cont
			#Range range => printLine("{field.name} in {range.low}..{range.high}")
			else => printLine(field.name)
		}
	}
}
```

```output
speed in 0..10
name
```

A `match` on a type also takes types and traits as arms. A type arm holds when the type is that type and a trait arm when it implements the trait, and each narrows the type in its arm, as `==` and a constraint test do:

```celvi
~ mod example
~
~ use std.fmt.Display
~ use std.io.printLine
~
describe[T: copy]: fun(value: T) -> i32 => match T
{
	i32 => value * 2
	bool, char => 1
	Display => 2
	else => 0
}

main: fun => printLine("{describe(12)} {describe(true)} {describe(1.5)}")
```

```output
24 1 2
```

## Items by position

Any list can be indexed: `list[k]` is the item a loop would give at position `k`, with the same members. Where the list's length isn't known, as for a generic type, a test on `length` has to come first:

```celvi
~ mod example
~
~ use std.fmt.Display
~ use std.io.printLine
~
Pair[A, B]: rec
{
	first: A
	second: B
}

describe[T]: fun(value: imm[T])
{
	if typeOf(T).fields.length > 0 && typeOf(T).fields[0].type: Display
		printLine("{typeOf(T).fields[0].name} = {typeOf(T).fields[0].of(*value)}")

	if typeOf(T).typeArguments.length < 2
		ret

	printLine("second argument: {typeOf(typeOf(T).typeArguments[1]).name}")
}

main: fun
{
	describe(@Pair[u8, i64](1, 2))
	describe(@3)
}
```

```output
first = 1
second argument: i64
```

The position is a constant or a loop's index, so `typeOf(U).fields[i]` inside `for field, i in typeOf(T).fields` pairs fields by position once `i < typeOf(U).fields.length` is known. For a list of types, such as `typeArguments`, the item is that type.

## Constants

Everything a description gives is a constant: names, lengths, indexes, case values and the results of tests. A `const` can hold one, and loops over fields, cases and type arguments run in [constant functions](constant-functions.md):

```celvi
~ mod example
~
~ use std.io.printLine
~
Weight: rec
{
	value: i32
}

Crate: rec
{
	#Weight(5)
	items: i32

	label: str
}

totalWeight[T]: const fun -> i32
{
	var total = 0
	for field in typeOf(T).fields
	{
		if field is #Weight weight
			total += weight.value
		else
			total += 1
	}

	ret total
}

weight: const i32 = totalWeight[Crate]()

main: fun
{
	printLine("{weight}")
}
```

```output
6
```

A constant function can call a field's trait members only if they can run while compiling. `field.of(value) is const Trait name` holds only for field types with an `impl const Trait`, and skips the others.

## Type arguments

A loop over `typeOf(T).typeArguments` runs once for each generic argument of the type. Its variable is the argument itself, named like a type parameter, so `typeOf(A)` describes it:

```celvi
~ mod example
~
~ use std.io.printLine
~
Pair[A, B]: rec
{
	first: A
	second: B
}

main: fun
{
	for A, i in typeOf(Pair[i32, str]).typeArguments
		printLine("{i}: {typeOf(A).name}")
}
```

```output
0: i32
1: str
```

A value argument, such as the `4` of `Grid[u8, 4]`, is listed too. `typeOf(A).isValue` tests for one, and where it's known to hold, `typeOf(A).value` is the value, an integer that takes the type its context needs, and `typeOf(A).type` is the value parameter's type, so `typeOf(typeOf(A).type)` describes it. Where it's known not to hold, `A` is a type that code can use, as in `sizeOf(A)`. Arrays list their element type and length, and pointers their target type:

```celvi
~ mod example
~
~ use std.io.printLine
~
Grid[T, const size: usize]: rec
{
	cells: array[T, size]
}

show[T]: fun
{
	for A in typeOf(T).typeArguments
	{
		if typeOf(A).isValue
			printLine("value {typeOf(A).value} of {typeOf(typeOf(A).type).name}")
		else
			printLine("type {typeOf(A).name}, {sizeOf(A)} bytes")
	}
}

main: fun
{
	show[Grid[u8, 4]]()
	show[array[f32, 2]]()
}
```

```output
type u8, 1 bytes
value 4 of usize
type f32, 4 bytes
value 2 of usize
```

## Comparing types

`==` and `!=` between two types tell whether they're the same type, as a constant. With a loop over a module's types, that's enough to number types, as a network protocol does for its messages:

```celvi
~ mod example
~
~ use std.io.printLine
~
Message: rec

#Message
Login: rec

Helper: rec

#Message
Chat: rec

idOf[P]: const fun -> i32
{
	var id = 0
	for T in modOf(example).types
	{
		if T is #Message
		{
			if T == P
				ret id
			
			id += 1
		}
	}

	ret -1
}

main: fun
{
	const login = idOf[Login]()
	const chat = idOf[Chat]()
	printLine("{login} {chat}")
}
```

```output
0 1
```

Where `==` holds, or `!=` doesn't, a type parameter or a loop's type on one side is the other side's type, just as a constraint test narrows it:

```celvi
~ mod example
~
~ use std.io.printLine
~
double[T: copy]: fun(value: T) -> i32
{
	if T == i32
		ret value + value

	ret -1
}

Flags: rec
{
	shown: bool
	saved: bool
	count: i32
}

main: fun
{
	val flags = Flags(true, false, 3)
	var set = 0
	for field in typeOf(Flags).fields
	{
		if field.type == bool && field.of(flags)
			set += 1
	}

	printLine("{double(4)} {double(true)} {set}")
}
```

```output
8 -1 1
```

A value of a type parameter's type can still only be moved whole, because elsewhere in the function its parts are unknown. To move out one of its parts, give it a variable of its own type first:

```celvi
~ mod example
~
~ use std.io.printLine
~
Text: own rec
{
	id: i32
}

Letter: own rec
{
	title: Text
	body: Text
}

read: fun(text: Text) => printLine("{text.id}")

open[T]: fun(value: T)
{
	if T == Letter
	{
		val letter: Letter = value
		read(letter.title)
	}
}

main: fun => open(Letter(Text(1), Text(2)))
```

```output
1
```

## Functions and methods

A loop over `typeOf(T).functions` runs once for each static function of the type, and a loop over `typeOf(T).methods` once for each method. Like fields, each has a `name`, attributes, and a `type`, here the function's type without its receiver. A constraint test on that type says how the function can be called, and inside it, `function.value(...)` calls a static function and `method.of(value)(...)` calls a method on a value:

```celvi
~ mod example
~
~ use std.io.printLine
~
Test: rec

ScoreTests: pub rec
{
	total: i32

	#Test
	adds: fun(mut self)
	{
		self.total = 2 + 3
		printLine("adds: {self.total == 5}")
	}

	#Test
	startsEmpty: fun(self)
	{
		printLine("startsEmpty: {self.total == 0}")
	}

	double: fun(self, x: i32) -> i32 => x * 2
}

run[T: default]: fun
{
	for method in typeOf(T).methods
	{
		if method is #Test && method.type: fun[]
		{
			var fixture = T()
			method.of(fixture)()
		}
	}
}

main: fun
{
	run[ScoreTests]()
}
```

```output
adds: true
startsEmpty: true
```

`method.of(value)` is always called right away. `value` must be something that can change, since some methods change it, unless `method.isMut` is known to be false: `if !method.isMut && method.type: fun[-> i32]` calls only methods that read, on a value behind an `imm` too. A type such as `fun[]` holds for functions that return something as well, and the result is discarded. Methods that take `own self` and operators aren't listed.

### Generic functions

Generic functions and methods are listed too. `function.isGeneric` tests for one, and `function.typeParameters` lists its type and value parameters, each with a `name`, `isValue`, and for a value parameter a `type`. A constraint test on a type parameter holds when its declared constraints guarantee it. Calling one takes written type arguments: `function.type[i32]` describes the function with those arguments, and a constraint test on it holds only when they meet the function's constraints and the call shape fits. Inside it, `function.value[i32](...)` and `method.of(value)[i32](...)` call that instance:

```celvi
~ mod example
~
~ use std.io.printLine
~
Test: rec

Suite: rec
{
	#Test
	sizes[T]: fun(self)
	{
		printLine("size of {typeOf(T).name} is {sizeOf(T)}")
	}
}

main: fun
{
	var suite = Suite()
	for method in typeOf(Suite).methods
	{
		if method is #Test && method.type[i32]: fun[]
			method.of(suite)[i32]()

		if method is #Test && method.type[f64]: fun[]
			method.of(suite)[f64]()
	}
}
```

```output
size of i32 is 4
size of f64 is 8
```

Without type arguments, a test on a generic function's type is false. Calling a listed function or method isn't possible in a constant function, as with other function values.

## Constants, properties and parameters

`typeOf(T).constants` lists a type's constants, and `constant.value` is the constant. `typeOf(T).properties` lists the properties that can be read: `property.of(value)` calls the getter, and where `property.isWritable` is known to hold, `property.of(value) = x` calls the setter. A function's or method's `parameters` lists its parameters, without the receiver. Each has a `name`, a `type` and attributes, and parameters take attributes written before them:

```celvi
~ mod example
~
~ use std.io.printLine
~
Range: rec
{
	low: i32
	high: i32
}

Unit: pub rec
{
	hp: i32

	maxHealth: const i32 = 50

	health: prop i32
	{
		get(self) => self.hp
		set(mut self, value) => self.hp = value
	}

	heal: fun(mut self, #Range(1, 10) amount: i32)
	{
		self.hp += amount
	}
}

copyProperties[T]: fun(target: ptr[T], source: imm[T])
{
	for property in typeOf(T).properties
	{
		if property.isWritable && property.type: copy
			property.of(*target) = property.of(*source)
	}
}

main: fun
{
	var a = Unit(1)
	copyProperties(@a, @Unit(8))
	printLine("{a.health}")
	for method in typeOf(Unit).methods
	{
		for parameter in method.parameters
		{
			if parameter is #Range range
				printLine("{method.name}.{parameter.name} in {range.low}..{range.high}")
		}
	}
}
```

```output
8
heal.amount in 1..10
```

Static properties, setters without a getter and `own self` getters aren't listed.

## Modules

`modOf(module)` describes a module the way `typeOf` describes a type. Its lists hold the module's `functions`, `constants`, `variables`, `types` and `traits`, and the `modules` nested in it. Functions, constants and variables at the top of a module take attributes, so a loop can find the ones marked for it:

```celvi group=modules file=main.ce
~ mod example
~
~ use std.io.printLine
~
Test: rec

main: fun
{
	for function in modOf(tests).functions
	{
		if function is #Test && function.type: fun[]
		{
			printLine("running {function.name}")
			function.value()
		}
	}

	for inner in modOf(tests).modules
		printLine("{inner.path} has {inner.functions.length} functions")
}
```

```celvi group=modules file=tests.ce
mod tests

use example.Test
use std.io.printLine

#Test
addsNumbers: fun
{
	printLine("  {1 + 2}")
}

helper: pub fun -> i32 => 4

#Test
countsLetters: fun
{
	printLine("  {"four".byteLength}")
}
```

```celvi group=modules file=tests/strings.ce
mod tests.strings

joins: pub fun
{
}
```

```output
running addsNumbers
  3
running countsLetters
  4
tests.strings has 1 functions
```

Items come in a fixed order: by project, libraries before the program, then by file path, then by their place in a file. Nested modules come in order of their names. `variable.value` is a module variable itself, and it can be changed where `variable.isWritable` is known to hold. A loop over `types` names each record and enum as a type, so `typeOf(T)` describes it and `run[T]()` passes it on.

A loop over `traits` names each trait the way a [`trait` parameter](trait-objects.md#trait-parameters) does. Traits take attributes too, so a loop can find the ones marked for it and test a type against each:

```celvi
~ mod example
~
~ use std.io.printLine
~
Component: rec

#Component
Health: trait
{
	hp: fun(self) -> i32
}

#Component
Named: trait
{
	title: fun(self) -> str
}

Hero: rec

Hero: impl Health
{
	hp: fun(self) -> i32 => 10
}

components[T]: fun
{
	for K in modOf(example).traits
	{
		if K is #Component && T: K
			printLine("{typeOf(T).name} has {typeOf(K).name}")
	}
}

main: fun => components[Hero]()
```

```output
Hero has Health
```

Generic records, enums and traits have lists of their own, `genericTypes` and `genericTraits`, since a generic declaration isn't a type until it gets arguments. Each item describes the declaration, as a listed generic function does, and `box.type[i32]` is an instance. A test on an instance holds only when the arguments fit the declaration, so one loop can try shapes that only some declarations have, and the instance is a type only where such a test passed. In a constraint, an instance's brackets can declare names, so `T: box.type[V]` tests whether `T` is some instance of the declaration:

```celvi
~ mod example
~
~ use std.io.printLine
~
Box[T]: rec
{
	value: T
}

Pair[A, B]: rec
{
	first: A
	second: B
}

describe[T]: fun
{
	for box in modOf(example).genericTypes
	{
		if T: box.type[V]
			printLine("{typeOf(T).name} is a {box.name} of {typeOf(V).name}")

		if box.type[i32, bool]: copy
			printLine("{box.name}[i32, bool] takes {sizeOf(box.type[i32, bool])} bytes")
	}
}

main: fun => describe[Box[u8]]()
```

```output
Box[u8] is a Box of u8
Pair[i32, bool] takes 8 bytes
```

[`modOf`](language/modof.md) has the details.

## Generating declarations

A `for` or `if` among the members of a record, enum, trait or `impl` block writes out the members inside it: once for each item of a list, or once if a constant condition holds. The copies take the place of the template, all of one item's members before the next item's, and generated enum cases come after the written ones. A string in a member's name position gives the member its name, `field.type` is the field's type, and `field.of(value)` reaches the field:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	speed: f32

	for field in typeOf(Player).fields
		"get{field.name}": fun(self) -> field.type => field.of(self)
}

Changes: rec
{
	for field in typeOf(Player).fields
	{
		"{field.name}Changed": bool
		"old{field.name}": field.type
	}
}

main: fun
{
	val player = Player(7, 2.5)
	printLine("{player.gethealth()} {player.getspeed()}")

	var changes = Changes()
	changes.oldhealth = 4
	changes.healthChanged = true
	printLine("{changes.oldhealth} {changes.healthChanged} {changes.speedChanged}")
}
```

```output
7 2.5
4 true false
```

A template is checked once as written, like a loop body, with `field` standing for any field, so it's checked even when the list is empty, and a value of type `field.type` needs a test before it can do more than any type can. Then each copy is checked like a member written out by hand, with `field` standing for one field. If the condition of an `if` doesn't depend on `field` or a type parameter, the branch that isn't used is only parsed, like in a [`when`](conditional-compilation.md#code-in-other-builds-is-only-parsed). Any list can generate members, and the loops and conditions can test attributes and constraints. An enum can generate cases the same way, for example one case for each type in a module that has an attribute:

```celvi group=generated-cases file=main.ce
~ mod example
~
~ use example.messages.[Message, Ping, Pong]
~ use std.io.printLine
~
Packet: enum
{
	for T in modOf(messages).types
		if T is #Message
			"{typeOf(T).name}"(value: T)
}

describe: fun(packet: Packet) -> i32 => match packet
{
	Ping(val ping) => ping.id
	Pong(val pong) => pong.id + pong.delay
}

main: fun
{
	printLine("{describe(Packet.Ping(Ping(1)))} {describe(Packet.Pong(Pong(2, 3)))}")
}
```

```celvi group=generated-cases file=messages.ce
mod example.messages

Message: pub rec

#Message
Ping: pub rec
{
	id: i32
}

#Message
Pong: pub rec
{
	id: i32
	delay: i32
}
```

```output
1 5
```

A declaration's templates see the members written in it, and everything other declarations generate. Declarations are expanded in the order their templates read each other, so `Mirror` below copies the fields `Player` generates, while `Player`'s own templates list only its written fields. The same goes for everything a template can ask, such as a type's size, whether it can be copied, which traits it implements or the value of a constant. Templates that read each other's output in a cycle are an error, and so is a template that asks for the size of its own type or whether that type can be copied. The index of a `for` and an `if` with `else` work as they do in statements:

```celvi
~ mod example
~
~ use std.io.printLine
~
Stats: rec
{
	armor: i64
	speed: f32
}

Player: rec
{
	for field in typeOf(Stats).fields
		"base{field.name}": field.type

	health: i32

	for field, i in typeOf(Player).fields
		"{field.name}Slot": const i32 = i
}

Mirror: rec
{
	for field in typeOf(Player).fields
		"{field.name}Copy": field.type
}

Sizes: rec
{
	if sizeOf(Mirror) > 16
		tier: const i32 = 2
	else
		tier: const i32 = 1
}

main: fun
{
	printLine("{typeOf(Mirror).fields.length} {Player.healthSlot} {Sizes.tier}")
}
```

```output
3 0 1
```

In a trait, a list or condition can't depend on `Self`, since every implementer of a trait has the same members. The members' types can depend on it.

### Local names

A name after a generated declaration's computed name is a local name for it, usable everywhere inside the template that declares it. In each copy it means that copy's declaration, so `self.changed` below is `self.healthChanged` in the copy for `health` and `self.speedChanged` in the copy for `speed`. Code outside the template uses the real names:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	speed: i32

	for field in typeOf(Player).fields
	{
		"{field.name}Changed" changed: bool

		"set{field.name}": fun(mut self, value: field.type)
		{
			if field.isWritable
				field.of(self) = value

			self.changed = true
		}
	}
}

main: fun
{
	var player = Player()
	player.sethealth(5)
	printLine("{player.health} {player.healthChanged} {player.speedChanged}")
}
```

```output
5 true false
```

Any generated declaration can have a local name: a member of a record, enum, trait or `impl` block, an enum case, or a function, variable or type at the top of a module. The local name is written wherever the real name would be, including in patterns:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	speed: i32
}

Change: enum
{
	none

	for field in typeOf(Player).fields
	{
		"{field.name}" changed(value: i32)

		"make{field.name}": fun(value: i32) -> Change => changed(value)

		"new{field.name}": fun(self, old: i32) -> i32
		{
			if self is changed(val value)
				ret value

			ret old
		}
	}
}

main: fun
{
	val change = Change.makespeed(8)
	printLine("{change.newhealth(5)} {change.newspeed(3)}")
}
```

```output
5 8
```

Local names follow the naming rules of what they name, and a local name that names more than one member, written or generated, is an error. A parameter or local variable with the same name hides it. A local name reaches only the declarations of its own template, and only on the type the template belongs to: in a template of `Box[T]`, it isn't a member of `Box[i32]`. Other code finds the member through a test.

### Finding a generated member

`field is typeOf(Player).changed flag` asks whether `Player` generated a member with the local name `changed` for this field. Where the test holds, `flag` describes that member, like the variable of a loop: `flag.name` is its name, `flag.of(value)` reaches a field, and a function, property, constant or enum case is used as it is in a loop over its list. The test works in any loop, in functions and in the templates of other types:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	speed: i32

	for field in typeOf(Player).fields
		"{field.name}Changed" changed: bool

	clearChanges: fun(mut self)
	{
		for field in typeOf(Player).fields
		{
			if field is typeOf(Player).changed flag
				flag.of(self) = false
		}
	}
}

Tracker: rec
{
	player: Player

	for field in typeOf(Player).fields
		if field is typeOf(Player).changed flag
			"touch{field.name}": fun(mut self) => flag.of(self.player) = true
}

main: fun
{
	var tracker = Tracker()
	tracker.touchspeed()
	for field in typeOf(Player).fields
	{
		if field is typeOf(Player).changed flag
			printLine("{field.name}: {flag.name} is {flag.of(tracker.player)}")
	}

	tracker.player.clearChanges()
	printLine("{tracker.player.speedChanged}")
}
```

```output
health: healthChanged is false
speed: speedChanged is true
false
```

The test fails for a field `Player` generated nothing for, such as `healthChanged` itself, or a field the template's condition left out. Items are matched by what they are, so it doesn't matter that code elsewhere sees fewer fields or sees them in another position.

What the generated declaration says is known without more tests: `changed: bool` makes `flag.of(value)` a `bool`, writable where the field can be changed. If its type is `field.type`, it's the type of the field that was tested. The conditions of its template hold too, so a member generated under `if field.type: copy` can be set from a copy of the field:

```celvi
~ mod example
~
~ use std.io.printLine
~
Name: own rec
{
	id: i32
}

Player: own rec
{
	health: i32
	name: Name
}

Summary[T]: rec
{
	for field in typeOf(T).fields
	{
		if field.type: copy
			"{field.name}Copy" copied: field.type
	}

	new: op(value: imm[T])
	{
		for field in typeOf(T).fields
		{
			if field is typeOf(Summary[T]).copied copied
				copied.of(self) = field.of(*value)
		}
	}
}

main: fun
{
	val player = Player(30, Name(1))
	printLine("{Summary[Player](@player).healthCopy}")
}
```

```output
30
```

A type's own templates see only its written members, so their conditions can't use this test on the type itself; the functions they generate can. The local name has to be declared once in the type, in a template with one loop, and the member has to be visible where the test is.

### Copying parameter lists

In a generated function, `...f.parameters args` stands for the parameters of a listed function `f`, in order, with their names, types and defaults. `f.result` is its result type, and a copy for a function without a result has none either. In the body, `...args` passes the parameters on, `args.length` counts them, and a loop over `args` gives each one's `name`, `type`, attributes and `value`, the parameter itself:

```celvi
~ mod example
~
~ use std.fmt.Display
~ use std.io.printLine
~
Traced: rec

#Traced
add: fun(a: i32, b: i32 = 10) -> i32 => a + b

#Traced
greet: fun(name: str) => printLine("hi {name}")

for f in modOf(example).functions
{
	if f is #Traced
	{
		"traced{f.name}": fun(...f.parameters args) -> f.result => f.value(...args)

		"show{f.name}": fun(...f.parameters args)
		{
			for arg in args
			{
				if arg.type: Display
					printLine("{f.name}.{arg.name} = {arg.value}")
			}
		}
	}
}

main: fun
{
	printLine("{tracedadd(5)}")
	tracedgreet("there")
	showadd(1, 2)
}
```

```output
15
hi there
add.a = 1
add.b = 2
```

Written parameters can come before or after the copied ones, and the name after the list can be left out. Copying works where a template's items are known, not in a template over a generic type's parameters, and not for variadic functions.

`...args` can always go back to the function it came from. Passing it to anything else needs a test, since each copy has different parameters. `args.fit(log)` is true in the copies whose parameters `log` accepts, and lets `log(...args)` through. A test of the function's shape, such as `f.type: fun[i32, i32 -> i32]`, gives each parameter's type, so `args[0].value` is an `i32`:

```celvi
~ mod example
~
~ use std.io.printLine
~
Traced: rec

#Traced
add: fun(a: i32, b: i32) -> i32 => a + b

#Traced
greet: fun(name: str) => printLine("hi {name}")

log: fun(name: str) => printLine("log {name}")

for f in modOf(example).functions
{
	if f is #Traced
	{
		"logged{f.name}": fun(...f.parameters args)
		{
			if args.fit(log)
				log(...args)

			if f.type: fun[i32, i32 -> i32]
				printLine("{args[0].value + args[1].value}")
		}
	}
}

main: fun
{
	loggedadd(2, 3)
	loggedgreet("there")
}
```

```output
5
log there
```

`-> f.result => f.value(...args)` forwards whether or not there's a result. Anything else that uses the result, or names `f.result` as a type in a body, needs `f.hasResult` to be known first. In each copy, an `if` on a constant condition is checked as the branch it takes, so one body serves both kinds:

```celvi
~ mod example
~
~ use std.fmt.Display
~ use std.io.printLine
~
Traced: rec

#Traced
add: fun(a: i32, b: i32) -> i32 => a + b

#Traced
greet: fun(name: str) => printLine("hi {name}")

for f in modOf(example).functions
{
	if f is #Traced
	{
		"traced{f.name}": fun(...f.parameters args) -> f.result
		{
			if f.hasResult
			{
				val result: f.result = f.value(...args)
				if f.result: Display
					printLine("{f.name} gave {result}")

				ret result
			}

			f.value(...args)
		}
	}
}

main: fun
{
	tracedadd(2, 3)
	tracedgreet("there")
}
```

```output
add gave 5
hi there
```

Type parameters copy the same way, with their constraints. `[...f.typeParameters ps]` in a generated declaration's brackets gives it the listed function's type parameters, and `...ps` passes them on, so a generic function gets a wrapper with the same signature. For a `genericTypes` item, the copied parameters can declare a new generic type over it, or implement a trait for all its instances:

```celvi
~ mod example
~
~ use std.io.printLine
~
Describe: trait
{
	describe: fun(self) -> str
}

Traced: rec

#Traced
twice[T: copy]: fun(value: T) -> T => value

#Traced
Box[T: copy]: rec
{
	value: T
}

for f in modOf(example).functions
	if f is #Traced && f.isGeneric
		"traced{f.name}"[...f.typeParameters ps]: fun(...f.parameters args) -> f.result => f.value[...ps](...args)

for box in modOf(example).genericTypes
{
	if box is #Traced
	{
		"{box.name}Ref"[...box.typeParameters ps]: rec
		{
			target: ptr[box.type[...ps]]
		}

		box.type[...box.typeParameters ps]: impl Describe
		{
			describe: fun(self) -> str => typeOf(box.type[...ps]).name
		}
	}
}

main: fun
{
	var box = Box(tracedtwice(3))
	val ref = BoxRef(@box)
	ref.target.value = 5
	printLine("{box.value} {box.describe()}")
}
```

```output
5 Box[i32]
```

### In generic types

A template in a generic record or trait can loop over its type parameters. Each instance gets its own copies, so `Soa[Vec3]` has `xs`, `ys` and `zs`, and `Soa[Pair]` has `keys` and `values`. The template is checked once with stand-ins, as a loop body is, so a field's value needs the same tests it needs in a loop. Code that uses `Soa[T]` with `T` unknown can't name the copies.

```celvi
~ mod example
~
~ use std.io.printLine
~
Vec3: rec
{
	x: f32
	y: f32
	z: f32
}

Soa[T]: rec
{
	count: usize

	for field in typeOf(T).fields
	{
		"{field.name}s": array[field.type, 4]

		if field.type: copy
			"read{field.name}": fun(self, value: T) -> field.type => field.of(value)
	}
}

Visitor[T]: trait
{
	for field in typeOf(T).fields
		"visit{field.name}": fun(mut self, value: field.type)
}

Counter[T]: rec impl Visitor[T]
{
	count: i32

	for field in typeOf(T).fields
		"visit{field.name}": fun(mut self, value: field.type) => self.count += 1
}

walk[V: Visitor[Vec3]]: fun(visitor: ptr[V], point: Vec3)
{
	visitor.visitx(point.x)
	visitor.visity(point.y)
	visitor.visitz(point.z)
}

main: fun
{
	var points = Soa[Vec3]()
	points.ys[2] = 1.5
	printLine("{points.ys[2]} {points.ready(Vec3(1, 2, 3))}")

	var counter = Counter[Vec3]()
	walk(@counter, Vec3(1, 2, 3))
	printLine("{counter.count}")
}
```

```output
1.5 2
3
```

`Visitor[Vec3]` requires `visitx`, `visity` and `visitz`. An impl for a concrete instance is checked where it's written. A generic impl like `Counter[T]` is checked for each instance where it's used, so `Counter[Vec3]` meets `V: Visitor[Vec3]` because its own copies match. An error that only one instance has, such as two copies with the same name, is reported where the instance is named, or at the generated member when only generic code names it.

Generated fields are dropped like written ones, in reverse order of all the fields. In generic code, where the copies aren't known yet, a value whose generated fields could own something is moved when it's passed on, so using it again is an error. Generating only fields that pass `field.type: copy` keeps the value copyable:

```celvi
~ mod example
~
~ ext
~ {
~ 	printf: fun(format: cstr, ...) -> i32
~ }
~
Text: own rec
{
	id: i32

	drop: op
	{
		printf("drop %d\n", self.id)
	}
}

Letter: own rec
{
	title: Text
	body: Text
	pages: i32
}

Draft[T]: own rec
{
	for field in typeOf(T).fields
		"{field.name}Draft": field.type
}

Summary[T]: rec
{
	for field in typeOf(T).fields
	{
		if field.type: copy
			"{field.name}Summary": field.type
	}
}

discard[T]: fun(draft: Draft[T])
{
	printf("discarding\n")
}

count[T]: fun(summary: Summary[T]) -> usize => typeOf(Summary[T]).fields.length

countTwice[T]: fun(summary: Summary[T]) -> usize => count(summary) + count(summary)

main: fun
{
	discard(Draft[Letter](Text(1), Text(2), 3))
	printf("%d\n", i32(countTwice(Summary[Letter](3))))
}
```

```output
discarding
drop 2
drop 1
2
```

While `T` is unknown, a record with generated fields can't be built field by field, so `Soa[T](count)` is an error. `Soa[T]()` needs every field to have a default, generated ones included. A constructor sets the generated fields in a loop over the template's list, using [their local name](#finding-a-generated-member):

```celvi
~ mod example
~
~ use std.containers.List
~ use std.io.printLine
~
Point: rec
{
	x: i32
	y: i32
}

Columns[T]: own rec
{
	for field in typeOf(T).fields
		"{field.name}s" items: List[field.type]

	new: op
	{
		for field in typeOf(T).fields
		{
			if field is typeOf(Columns[T]).items items
				items.of(self) = List[field.type]()
		}
	}
}

main: fun
{
	var columns = Columns[Point]()
	columns.xs.add(3)
	columns.xs.add(4)
	printLine("{columns.xs.count} {columns.ys.count}")
}
```

```output
2 0
```

The loop has to set the field for every item that has one. Leaving the loop early, or skipping such an item, leaves fields uninitialized, which is an error.

A loop over the type's own fields sets each of them too, written and generated. In a type without type parameters, a test that gives the same answer for every field doesn't count as skipping one:

```celvi
~ mod example
~
~ use std.io.printLine
~
Counter: rec
{
	start: i32

	new: op(start: i32) => self.start = start
}

Counters: rec
{
	hits: Counter
	misses: Counter

	new: op
	{
		for field in typeOf(Counters).fields
		{
			if field.isWritable && field.type: new(i32)
				field.of(self) = field.type(10)
		}
	}
}

main: fun
{
	val counters = Counters()
	printLine("{counters.hits.start} {counters.misses.start}")
}
```

```output
10 10
```

A trait's templates can generate properties and constants as well as functions. A generic impl's copies can implement any member of the trait, written or generated: whatever the impl's written members leave out is looked for among each instance's copies, and a copy takes the place of a default. An instance that still lacks a member is an error where it's named, such as `'Box[Text]' needs 'Shown.health'`:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	level: i32
}

Columns[T]: trait
{
	for field in typeOf(T).fields
	{
		"{field.name}Index": const i32
		"{field.name}Label": get(self) -> str
	}
}

Table[T]: rec

Table[T]: impl Columns[T]
{
	for field, i in typeOf(T).fields
	{
		"{field.name}Index": const i32 = i
		"{field.name}Label": get(self) -> str => field.name
	}
}

describe[C: Columns[Player]]: fun(columns: C)
{
	printLine("{C.levelIndex} {columns.healthLabel}")
}

main: fun
{
	describe(Table[Player]())
}
```

```output
1 health
```

Generated members can take attributes, whose values are worked out for each copy, so they can use the item, the size of `T` or an attribute the item was tested for:

```celvi
~ mod example
~
~ use std.io.printLine
~
Column: rec
{
	index: i32
	label: str
}

Range: rec
{
	low: i32
	high: i32
}

Player: rec
{
	#Range(0, 100)
	health: i32
	level: i32
}

Changes[T]: rec
{
	for field, i in typeOf(T).fields
	{
		#Column(i, "{field.name}!")
		"{field.name}Changed": bool

		if field is #Range range
		{
			#Range(range.low, range.high / 2)
			"{field.name}Half": i32
		}
	}
}

main: fun
{
	for field in typeOf(Changes[Player]).fields
	{
		if field is #Column column
			printLine("{field.name} {column.index} {column.label}")

		if field is #Range range
			printLine("{field.name} {range.low}..{range.high}")
	}
}
```

```output
healthChanged 0 health!
healthHalf 0..50
levelChanged 1 level!
```

Besides fields and functions, a generic record's templates can generate constants, `val`s, properties and constructors for each instance. A generic `impl` block's templates can generate whatever that block can declare: functions and properties, constructors in a block in the type's own module, and constants in an extension block. Constructors have no computed name; each instance gets one per item, and two with the same parameter types are an error for that instance:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	name: str
}

Columns[T]: rec
{
	for field, i in typeOf(T).fields
	{
		"{field.name}Index": const i32 = i
		"{field.name}Label": get -> str => field.name
	}
}

Slot[T]: rec
{
	which: str

	for field in typeOf(T).fields
	{
		new: op(value: field.type)
		{
			self.which = field.name
		}
	}
}

main: fun
{
	printLine("{Columns[Player].nameIndex} {Columns[Player].healthLabel}")
	printLine("{Slot[Player](3).which} {Slot[Player]("hi").which}")
}
```

```output
1 health
health name
```

A generic enum's templates can generate its cases the same way. Each instance has its written cases and then one copy per item, with the values after the written ones; an instance with no cases at all, or with two cases of the same name, is an error where it's named:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	level: u8
}

Changed[T]: enum
{
	none

	for field in typeOf(T).fields
		"{field.name}"(value: field.type)
}

describe: fun(change: Changed[Player]) -> i32 => match change
{
	none => 0
	health(val amount) => amount
	level(val amount) => i32(amount) * 10
}

main: fun
{
	printLine("{describe(Changed[Player].health(5))} {describe(Changed[Player].level(2))}")
}
```

```output
5 20
```

In an `enum match`, each generated case lists its values like a written case, and they can depend on the item, such as its position. Each instance checks its values as the declaration checks written ones: a value listed twice, a value that overflows, or a missing `else` case is an error where the instance is named. A generated case can't be the `else` case:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	level: i32
}

Changes[T]: enum match u32
{
	none = 0
	several(bits) = else

	for field, i in typeOf(T).fields
		"{field.name}" = u32(1) << i
}

describe: fun(changes: Changes[Player]) -> str => match changes
{
	none => "none"
	health => "health"
	level => "level"
	several(_) => "several"
}

main: fun
{
	printLine("{describe(Changes[Player](2))} {describe(Changes[Player](3))}")
}
```

```output
level several
```

While a template as written has errors, its copies report nothing more. An error that only some copies have says which items they're for, as in "In the copies for 'x' and 'z'". Warnings and hints about how the code is written, such as unreachable code or an unused variable, appear only when every copy has them: a test on the item makes a branch dead in some copies, and that's what the test is for. Warnings about what one copy does, such as a float pattern for a `f32` field, are shown for the copies that have them.

### Generated requirements

A `for` or `if` in a trait's `req` list adds a requirement for each item, on the next line or between braces. A visitor can require a `visit` for every statement type in a module, so adding a statement type without handling it is an error in every visitor:

```celvi group=generated-requirements file=main.ce
~ mod example
~
~ use example.syntax.[If, Return, Statement]
~ use std.io.printLine
~
Visit[N, R]: trait
{
	visit: fun(mut self, node: imm[N]) -> R
}

VisitsStatements[R]: trait req
	for T in modOf(syntax).types
		if T: Statement
			Visit[T, R]

StatementVisitor[R]: trait req VisitsStatements[R]
{
	dispatch: fun(mut self, node: dyn[Statement]) -> R
	{
		for T in modOf(syntax).types
		{
			if T: Statement && Self: Visit[T, R] && *node is T statement
				ret self.visit(@statement)
		}

		panic
	}
}

Printer: rec

Printer: impl StatementVisitor[str]
{
	visit: fun(mut self, node: imm[If]) -> str => "if"
	visit: fun(mut self, node: imm[Return]) -> str => "return"
}

main: fun
{
	var printer = Printer()
	val first = If()
	val second = Return()
	printLine("{printer.dispatch(@first)} {printer.dispatch(@second)}")
}
```

```celvi group=generated-requirements file=syntax.ce
mod example.syntax

Statement: pub trait

If: pub rec impl Statement

Return: pub rec impl Statement
```

```output
if return
```

Keeping the generated part in a trait of its own, like `VisitsStatements` here, keeps the main trait's `req` list short. Another `req` item can follow a generated one after a `+` at the end of its line.

Generated functions and properties can be used through `dyn` like written ones. In a generic trait, the list can loop over the trait's type parameters, and each instance gets its own requirements. `Handles[Player]` requires `Handle[i32]` and `Handle[u8]`, and a bound `H: Handles[Player]` or a `dyn[Handles[Player]]` gives both `handle` methods:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	level: u8
}

Handle[V]: trait
{
	handle: fun(self, value: V) -> i32
}

Handles[T]: trait req
	for field in typeOf(T).fields
		Handle[field.type]
{
}

Logger: rec

Logger: impl Handle[i32]
{
	handle: fun(self, value: i32) -> i32 => value
}

Logger: impl Handle[u8]
{
	handle: fun(self, value: u8) -> i32 => i32(value) * 10
}

Logger: impl Handles[Player]
{
}

run[H: Handles[Player]]: fun(handler: H) -> i32 => handler.handle(3) + handler.handle(u8(2))

main: fun
{
	printLine("{run(Logger())}")
	val logger = Logger()
	val viewed: dyn[Handles[Player]] = @logger
	printLine("{viewed.handle(u8(4))}")
}
```

```output
23
40
```

### At the top of a module

A `for` or `if` between a module's declarations writes out whole functions, constants, variables, types and `impl` blocks. An `impl` for every marked type works like a derive, and testing the trait first skips types that already implement it:

```celvi group=generated-module file=main.ce
~ mod example
~
~ use example.units.[Archer, Knight, Named, Wall]
~ use std.io.printLine
~
Describe: trait
{
	describe: fun(self) -> str
}

for T in modOf(units).types
	if T is #Named && T: !Describe
		T: impl Describe
		{
			describe: fun(self) -> str => typeOf(T).name
		}

for T in modOf(units).types
	if T is #Named
		"{typeOf(T).name}Changes": rec
		{
			for field in typeOf(T).fields
				"{field.name}Changed": bool
		}

show[T: Describe]: fun(value: T) => printLine(value.describe())

main: fun
{
	show(Archer(3))
	show(Knight(4))
	show(Wall())

	var changes = KnightChanges()
	changes.healthChanged = true
	printLine("{changes.healthChanged}")
}
```

```celvi group=generated-module file=units.ce
mod example.units

use example.Describe

Named: pub rec

#Named
Archer: pub rec
{
	range: i32
}

#Named
Knight: pub rec
{
	health: i32
}

#Named
Wall: pub rec impl Describe
{
	describe: fun(self) -> str => "a wall"
}
```

```output
Archer
Knight
a wall
true
```

A generated type can be generic and have templates over its own type parameters. Each type written out is then a generic type of its own:

```celvi
~ mod example
~
~ use std.io.printLine
~
Point: rec
{
	x: i32
	y: i32
}

Weights: rec
{
	light: i32
	heavy: i32
}

for weight, i in typeOf(Weights).fields
	"{weight.name}Sum" Sum[T]: rec
	{
		for field in typeOf(T).fields
		{
			"{field.name}s" total: i32
			"add{field.name}": fun(mut self, value: i32) => self.total += value * (i + 1)
		}
	}

main: fun
{
	var light = lightSum[Point]()
	light.addy(4)
	var heavy = heavySum[Point]()
	heavy.addy(4)
	printLine("{light.ys} {heavy.ys}")
}
```

```output
4 8
```

Imports, modules and `ext` blocks can't be generated. A file's templates see what its other templates generate, except in the lists of `modOf`: there, `modOf(example).types` doesn't list `KnightChanges`. In the templates inside a generated type, it does.

## Private fields

A loop lists only the fields that can be read where it's written, and `fields.length` counts the same ones. A type's own members see its `pvt` fields, and so does a trait's default body looping over `Self`. Anywhere else, a loop sees the fields that code there could read by name. A generic function sees the same fields for every type it's given: those readable in its own module.

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	cooldown: pvt f32

	listed: fun(self) -> usize => typeOf(Player).fields.length
}

count[T]: fun -> usize => typeOf(T).fields.length

main: fun
{
	printLine("{Player().listed()} {count[Player]()}")
}
```

```output
2 1
```

A declaration with an attribute is listed everywhere: any loop, in any module or project, can read, call and change it as if it were public, where the declaration itself allows it. That's how a library finds what a program marked for it, private or not:

```celvi group=private file=main.ce
~ mod example
~
~ use std.io.printLine
~
Save: rec

saved[T]: fun(value: imm[T])
{
	for field in typeOf(T).fields
	{
		if field is #Save
			printLine("saving {field.name}")
		else
			printLine("skipping {field.name}")
	}
}

main: fun
{
	val player = game.Player.start()
	saved(@player)
}
```

```celvi group=private file=game.ce
mod game

use example.Save

Player: pub rec
{
	#Save
	health: pvt i32

	cooldown: pvt f32

	name: str

	start: fun -> Player => Player()
}
```

```output
saving health
skipping name
```

## Visibility

`field.visibility` is how a declaration was written: `public`, `module` for `mod`, `private` for `pvt`, and `project` for a declaration of a module without a keyword. A member without a keyword is `public`, since it can be used wherever its type can. Functions, methods, properties, constants and variables have it too, and `typeOf(T).visibility` gives a type's own.

The value has the type `visibility`, an enum that can be compared, matched, stored and passed on:

```celvi
~ mod example
~
~ use std.io.printLine
~
Player: rec
{
	health: i32
	cooldown: mod f32
	secret: pvt i32

	describe: fun
	{
		for field in typeOf(Player).fields
			printLine("{field.name}: {label(field.visibility)}")
	}
}

label: fun(value: visibility) -> str
{
	match value
	{
		private => ret "private"
		module => ret "module"
		project => ret "project"
		public => ret "public"
	}
}

Changes[T]: rec
{
	for field in typeOf(T).fields
	{
		if field.visibility == public
			"{field.name}Changed": bool
	}
}

main: fun
{
	Player.describe()
	printLine("{typeOf(Changes[Player]).fields.length} {label(typeOf(Player).visibility)}")
}
```

```output
health: public
cooldown: module
secret: private
1 project
```

A loop still lists only what can be used where it's written, whatever is tested. A `pvt set` field has the visibility it's read with; `field.isWritable` tells whether it can be changed.

## Limits

- Unions have no fields to list, since nothing says which one holds a value.
- A field can't be moved out of a value unless its type is known to copy.
- Only fields, records, enums, traits, enum cases, the functions, parameters, properties and constants of records and enums, and the functions, parameters, constants and variables of modules take attributes.
