# Celvi Style Standard

The standard library follows these rules, and they are the expected default for user code. Types are PascalCase and values are camelCase. The compiler gives hints about casing and about a `var` that never changes, and doesn't check the rest.

## Names at a glance

| Kind | Casing | Examples |
| --- | --- | --- |
| Types (records, enums, unions) | PascalCase | `Enemy`, `List[T]`, `Option[T]` |
| Built-in types | lowercase | `i32`, `f64`, `bool`, `str`, `ptr[T]`, `array[T, length]` |
| Traits | PascalCase | `Hash`, `Eq`, `Iterator`, `Display` |
| Built-in constraints | lowercase keywords | `copy`, `default`, `ext` |
| Functions, methods, properties | camelCase | `addItem`, `isEmpty`, `withCapacity` |
| Variables, parameters, fields | camelCase | `playerCount`, `isVisible` |
| Constants | camelCase | `maxPlayers`, `gravity` |
| Enum cases | camelCase | `north`, `moveTo(x, y)` |
| Type parameters | single uppercase letters | `T`, `K`, `V`, `E` |
| Value parameters | camelCase | `capacity`, `length` |
| Module path segments | lowercase, camelCase when multi-word | `game.worldGen`, `std.collections` |
| Source files | camelCase | `worldGen.ce`, `main.ce` |
| Projects | camelCase | `gameServer.celp` |

## Types and traits

- **Built-in types keep their lowercase names:** `i32`, `f64`, `bool`, `str`, `cstr`, `ptr[T]`, `array[T, length]`.
- **Every other type is PascalCase,** standard library included: `List`, `Option`, `String`, `Enemy`.
- **Traits are bare capability or role words in PascalCase:** `Hash`, `Eq`, `Ord`, `Display`, `Iterator`, `Shape`. Abbreviations are fine, as the keywords are abbreviated too. No `-able` adjectives (`Hashable`) and no `I` prefix (`IShape`).
- **Built-in constraints stay lowercase keywords:** `copy`, `default`, `ext`, `atomic`.

```celvi
Shape: trait
{
	area: fun(self) -> f64
}

Circle: rec impl Shape
{
	radius: f64

	area: fun(self) -> f64 => 3.14159 * self.radius * self.radius
}
```

## Functions, methods and properties

1. **camelCase** for functions, methods and properties.
2. **Booleans ask a question:** `isEmpty`, `hasValue`, `canRead`, `contains`, never a bare adjective like `empty`.
3. **Actions are verbs, values are nouns.** Something with side effects is named for what it does (`add`, `reserve`, `clear`, `remove`). Something without side effects is named for what it gives (`count`, `capacity`, `first`).
4. **Conversions use the conversion operators,** `as` for implicit and `new: op(self) -> T` for explicit, never `toX` methods.
5. **Named constructors are static functions named for how they build** (`empty`, `withCapacity`, `from`, `parse`). The plain constructor stays `new`, called as `List[T]()`.

```celvi
Buffer: rec
{
	data: pvt ptr[i32]
	length: pvt set i32

	isEmpty: get(self) -> bool => self.length == 0

	new: op(length: i32)
	{
		self.data = malloc(usize(length) * sizeOf(i32))
		self.length = length
	}

	empty: fun -> Buffer => Buffer(0)

	clear: fun(mut self) => self.length = 0
}
```

## Values

Every value is camelCase: variables, parameters, fields, constants, trait constants and enum cases.

- **Boolean variables and fields take the same prefixes as boolean methods:** `isVisible`, `hasFocus`. An option is named after what it turns on: `replace`, `followLinks`, `recursive`.
- **No prefixes or suffixes for members or privacy** (`_count`, `mCount`, `count_`). Fields are always reached through `self.`, and visibility comes from `pub`, `mod` and `pvt`.
- **Single letters only for loop indices and tiny lambdas:** `for i in 0..count`, `fun(x) => x * 2`.
- **Constants are camelCase too,** not SCREAMING\_CASE or PascalCase: `maxPlayers: const i32 = 4`, and in a type `array[Item, slotCount]`.
- **Enum cases are camelCase,** with or without a payload: `north`, `holdPosition`, `moveTo(x: i32, y: i32)`, used as `Command.moveTo(3, 4)`.

```celvi
maxPlayers: const i32 = 4

Command: enum
{
	holdPosition
	moveTo(x: i32, y: i32)
}
```

## Type and value parameters

- **Type parameters are single uppercase letters:** `T`, `K` and `V` for keys and values, `T` and `E` for a result and its error. A descriptive PascalCase word is fine once letters stop being clear. No `T` prefix (`TKey`).
- **Value parameters are values, so they're camelCase:** `capacity`, not `N`. The built-in array is `array[T, const length: usize]`.

```celvi
Ring[T, const capacity: usize]: rec
{
	items: array[T, capacity]
	next: usize
}
```

## Modules, files and projects

- **Module path segments are short lowercase words,** camelCase when a segment needs several: `game.worldGen`, `std.collections`. Prefer a deeper path to a long segment. No underscores or hyphens.
- **Source files are camelCase and named for their main content:** `worldGen.ce`. The file name is not part of the module path. **Module paths should usually follow the folder structure:** a file in `game/worldGen/` declares `mod game.worldGen`. This is a best practice, not a hard rule, since a folder sometimes only groups files.
- **Project names are camelCase,** so the project, its root module and its output share one spelling: `gameServer.celp`, `mod gameServer`, `gameServer.exe`.
- **In the standard library,** `panic` lives in `std.process` beside `exit`, `abort` and `args`.

## Acronyms and numbers

- **Acronyms are capitalized like ordinary words, whatever their length.** The first letter follows the name's own casing: `HttpServer`, `IoError`, `Id`, `Utf8Decoder`, `userId`, `parseJson`, `httpClient`. Never all caps (`HTTPServer`), and no two-letter exception (`IOError`).
- **Numbers join their word with no separator:** `Vec3`, `utf8`, `int64Max`, `sha256`.

## Layout

- **Indent with tabs.**
- **Braces go on their own line,** for declarations and statements alike.
- **The body of an `if` or a loop gets braces once two of its lines start at the same indentation,** and has none otherwise. It sits on the next line, indented. So a single line has no braces, and neither has a statement that wraps onto one more line, or a loop that only holds another loop with a one-line body. A statement over three lines or more gets them.
- **If one branch of an `if` / `else if` / `else` chain needs braces, every branch gets them.**
- **A blank line follows everything that takes more than one line,** before a `ret` too. Single lines that belong to one step stay together, and a local stays with the `if` or loop that uses it first.
- **A blank line goes before a comment.**
- **Fields sit together,** and a blank line separates functions. Short `=>` functions that belong together may sit together.
- **Lines end by column 120,** with a tab counted as four columns.
- **A body that is a single expression is written `=> expr`,** for functions, methods, operators, getters, setters and lambdas, actions included. A `match` can be the whole body: `=> match e` with its arms below.
- **A long expression wraps after an operator or after `=>`,** never before: a line can't start with a binary operator, `=` or `=>`.

```celvi
clamp: fun(value: i32, low: i32, high: i32) -> i32
{
	if value < low
		ret low

	if value > high
		ret high

	ret value
}

volume: fun(width: i64, height: i64, depth: i64) -> i64 =>
	width * height * depth

area: fun(shape: Shape) -> f64 => match shape
{
	circle(val r) => 3.14159 * r * r
	rect(val w, val h) => w * h
}

grow: fun(counter: ptr[Counter]) => counter.value += 10

Grid: own rec
{
	width: usize
	height: usize
	cells: List[i32]

	clear: fun(mut self)
	{
		for row in 0..self.height
			for column in 0..self.width
				self.cells[row * self.width + column] = 0
	}

	raise: fun(mut self, amount: i32) -> i32
	{
		var highest = 0
		for row in 0..self.height
		{
			for column in 0..self.width
			{
				val index = row * self.width + column
				self.cells[index] += amount
				if self.cells[index] > highest
					highest = self.cells[index]
			}
		}

		ret highest
	}
}
```

## Function bodies

1. **Checks come first.** A function leaves as soon as something is missing, and ends with the real work, not indented. A branch that leaves has no `else`.
2. **With one line left, put it in an `if`. With several lines left, leave early instead.**
3. **A number that means something gets a name.** When only one function uses it, it's a `const` inside that function.
4. **A condition has one part, sometimes two.** A longer one becomes separate checks that return early. The cheap check comes first, so the costly one doesn't run when the answer is already known.
5. **An `if` has at most one `else if`.** More cases become a `match`.
6. **A loop that removes items runs backwards** when it can, so fewer items have to move.
7. **A function is short, or it's one sequence that reads from top to bottom.** More than 100 lines needs a really good reason.
8. **A function takes few parameters,** mostly one or two. Optional ones are fine, and so is a `bool` that changes one step.

In `hit`, several lines are left after the check. In `poison`, only one is:

```celvi
Enemy: rec
{
	health: i32
	armor: i32
	isInvincible: bool

	hit: fun(mut self, damage: i32)
	{
		if self.isInvincible || damage <= self.armor
			ret

		self.health -= damage - self.armor
		self.armor -= 1
	}

	poison: fun(mut self)
	{
		const damage = 2
		if !self.isInvincible
			self.health -= damage
	}
}
```

Checking the owner is cheap, and looking for space isn't:

```celvi
canBuild: fun(map: Map, site: Site, player: i32) -> bool
{
	if site.owner != player
		ret false

	ret map.hasSpace(site.width, site.height)
}
```

Three cases, so it's a `match`:

```celvi
pace: fun(speed: i32) -> str => match speed
{
	0 => "standing"
	1..=5 => "walking"
	else => "running"
}
```

The loop runs backwards, because it removes items:

```celvi
Effects: own rec
{
	active: List[Effect]

	removeExpired: fun(mut self)
	{
		var i = self.active.count
		while i > 0
		{
			i -= 1
			if self.active[i].isExpired
				self.active.removeAt(i)
		}
	}
}
```

## Failure

A panic can't be caught. It ends the whole program at once, whatever thread it happens in, and runs no `drop`.

1. **"There is none" is an `Option`:** a key that isn't in the map, or the weakest enemy when there are none. It's never a null pointer, -1 or an empty string.
2. **What the program can't control returns a `Result`:** files, the network, what a user types. The error says why it failed.
3. **Only a mistake in the calling code panics,** and only one the caller could have avoided by checking first. The `@panic` label says when. A state that should be impossible panics too.
4. **A value from outside is checked before it's used,** so a file, a user or another computer can never cause a panic.
5. **Running out of memory panics,** and so does a system that has no random numbers. Those are the only exceptions. Code that has to go on without memory calls an allocator itself, which returns `null`.
6. **An action that may have nothing to do returns a `bool`:** `HashSet.add` returns `false` when the value is already there.
7. **`try` goes in a name only when a version without it waits or panics,** like `lock` and `tryLock`.
8. **A panic message starts in lowercase and has no period,** because it follows the location: `Panic at arena.ce:36:4: damage is negative`.

An arena without enemies has no weakest one, a caller can check the amount and the index, and a disk can be full whatever the caller does:

```celvi
Arena: own rec
{
	enemies: List[Enemy]
	score: i32

	findWeakest: fun(self) -> Option[Enemy]
	{
		if self.enemies.count == 0
			ret none

		var weakest = self.enemies[0]
		for enemy in self.enemies
			if enemy.health < weakest.health
				weakest = enemy

		ret some(weakest)
	}

	/// Lowers an enemy's health by @[amount].
	/// @panic If @[amount] is negative or no enemy is at @[index].
	damage: fun(mut self, index: usize, amount: i32)
	{
		if amount < 0
			panic "damage is negative"

		self.enemies[index].health -= amount
	}

	saveScore: fun(self, path: Path) -> Result[IoError] => writeText(path, format("{self.score}"))
}
```

This hit comes from another player's computer, so it's checked before `damage` could panic:

```celvi
applyHit: fun(arena: ptr[Arena], hit: Hit) -> Result[HitError]
{
	if hit.amount < 0
		ret err(negativeDamage)

	if hit.target >= arena.enemies.count
		ret err(unknownEnemy)

	arena.damage(hit.target, hit.amount)
	ret ok
}
```

## Local bindings

1. **`val` by default.** Use `var` only when the binding is reassigned or changed in place. The compiler gives a hint, "'total' is never changed", on a `var` that nothing changes.
2. **Let the compiler infer types.** Write a type only when the compiler needs it, or when inference would pick the wrong one.
3. **A number that isn't the default type uses the shortest literal suffix that gives it:** `0u` for `u32`, `0u8`, `0i64`. Not `var total: u32 = 0` and not `u32(0)`.

```celvi
val enemy = spawn(30)
val count = 4
var total = 0u
for i in 0..count
	total += u32(i)
```

## Imports

- **Name what you use:** `use game.physics.Body`, or a list, `use game.geometry.[Point, area]`.
- **Past about three names from one module, import it whole** with `use game.geometry.*`, as long as the wildcard clashes with nothing.
- **One `use` per module,** sorted alphabetically by path.
- **`use when` lines come first,** right after `mod`.
- A bare module import (`use game.geometry`, then `geometry.area(1, 1)`) and fully qualified paths stay for occasional use.

```celvi
mod game.combat

use game.geometry.[Point, area]
use game.physics.Body

strike: fun(target: Point) -> i32 => area(target.x, target.y)
```

## Visibility

| Written as | Top-level declaration | Type member |
| --- | --- | --- |
| `pub` | exported to other projects | n/a |
| nothing | the whole project | same as its type |
| `pvt set` | n/a | readable outside, written only inside |
| `mod` | its module only | its module only |
| `pvt` | its file only | inside the type only |

1. **Use the narrowest level that works.** `pub` only for a library's API. Helpers used in one file are `pvt`. Everything else keeps the default, and `mod` is only for what a module's files share and the rest of the project shouldn't touch.
2. **Fields are open unless the type keeps an invariant on them.** Use `pvt set` when outside code should read a field but not write it, and `pvt` when outside code shouldn't see it. Don't write a property that only returns a private field.
3. **Write the visibility on each declaration.** Use a block (`pvt { … }`) only when about four or more neighboring declarations share it.
4. **Most visible first, least visible last:** `pub`, no mark, `pvt set`, `mod`, `pvt`. The next section applies this inside each group, except to private functions.

## Ordering

Group by kind first, then put the most visible first within each group, then break remaining ties by how the member takes its instance.

**A file:**

1. `mod`, then `use when`, then `use`
2. `ext` blocks
3. constants and globals
4. types, each followed by its `impl` blocks
5. functions
6. `main`, last

**A type:**

1. constants, then constant functions
2. static fields
3. static properties and getters
4. fields, in layout order; by visibility only where that costs no space, such as fields of the same size
5. properties and getters
6. constructors
7. `drop`
8. static constructors (`empty`, `withCapacity`)
9. static methods
10. methods
11. operators and conversions

A trait's members go in the group of their kind.

**A `pvt` function comes right after the function that uses it,** in a file and in a type, whatever its group. Each feature then reads from top to bottom. When several functions use it, it comes after all of them.

```celvi
Buffer: pub own rec
{
	maxLength: const i32 = 64

	created: pvt var i32 = 0

	live: get -> i32 => created

	data: pvt ptr[i32]
	length: pvt set i32
	capacity: pvt set i32

	isEmpty: get(self) -> bool => self.length == 0

	new: op(capacity: i32)
	{
		self.data = malloc(usize(capacity) * sizeOf(i32))
		self.length = 0
		self.capacity = capacity
		created += 1
	}

	drop: op
	{
		free(self.data)
		created -= 1
	}

	empty: fun -> Buffer => Buffer(0)

	valueAt: fun(self, index: i32) -> i32 => self.data[self.wrap(index)]

	wrap: pvt fun(self, index: i32) -> i32 => index % self.capacity

	fill: fun(mut self, value: i32)
	{
		for i in 0..self.capacity
			self.data[i] = value

		self.length = self.capacity
	}

	==: op(a: Buffer, b: Buffer) -> bool => a.length == b.length
}
```

**The receiver, the last tie-breaker:** `own self`, then `self`, then `mut self`. A member that consumes its instance comes first, then the ones that only look at it, then the ones that change it. Static members have no instance, which is why their groups come first.

- A `prop` with both accessors is placed by its getter's receiver.
- An operator on two values only looks at them, as in `==: op(a: Buffer, b: Buffer)`, so it goes with the `self` members.

```celvi
Inventory: rec
{
	items: ptr[i32]
	count: pvt set i32

	new: op(items: ptr[i32])
	{
		self.items = items
		self.count = 0
	}

	release: fun(own self) -> ptr[i32] => self.items

	first: fun(self) -> i32 => self.items[0]

	total: fun(self) -> i32
	{
		var sum = 0
		for i in 0..self.count
			sum += self.items[i]

		ret sum
	}

	add: fun(mut self, item: i32)
	{
		self.items[self.count] = item
		self.count += 1
	}
}
```

## Comments

1. **A comment is one short line above the code it's about.** It starts with a capital and has no period.
2. **There are four reasons to write one:** to label a step in a long function, to say what the caller did or must do, to explain something surprising, and to note what's missing.
3. **`// TODO` marks something missing, and `// TEMP` something that must be replaced.** Neither takes a colon.

```celvi
// Caller ensures the name isn't empty
firstByte: fun(name: str) -> u8 => name[0]
```

## Documentation comments

1. **`///` above the declaration,** for everything `pub`. `//` is for notes about the code itself.
2. **The first sentence says what it does,** on its own: "Copies a file." Lists and completion show only the first paragraph.
3. **Labels follow the text,** in this order: parameters as declared, `@ret`, `@panic`. Skip a label that would only repeat the name.
4. **Errors go in `@ret`,** one list item each, because they are return values.
5. **Names go in `@[name]`:** parameters, types and members. Keywords go in `@[$keyword]`, such as `@[$false]`. Backticks are for other code, such as `values[0]`.
6. **Overloads share a comment with `@use`** and describe only what differs.
7. **A module is described in `doc.ce`,** a file with nothing but the comment and the `mod` line.
8. **A member that implements a trait** gets a comment only when the trait's own isn't enough.
9. **Examples are the inside of a program:** `use` lines first, then statements. The module's own names need no `use`. An `output` block after one shows what it prints.

```celvi
/// Copies a file. To move one, use @[move].
///
/// @from The file to copy.
/// @to Where the copy goes.
/// @replace Whether a file already at @[to] is replaced.
/// @ret Fails with:
/// - @[ErrorKind.notFound] if nothing is at @[from]
/// - @[ErrorKind.alreadyExists] if @[to] exists and @[replace] is false
copy: pub fun(from: Path, to: Path, replace: bool = false) -> Result[IoError]
```
