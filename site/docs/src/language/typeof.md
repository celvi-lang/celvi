# `typeOf`

`typeOf` describes a type while compiling: its name, its fields, its cases, its generic arguments and their attributes.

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

main: fun
{
	printLine("{typeOf(Point).name}: {typeOf(Point).fields.length} fields")
	for field in typeOf(Point).fields
		printLine(field.name)
}
```

```output
Point: 2 fields
x
y
```

## Syntax

```forms
typeOf(Type)
typeOf(Type).name
typeOf(Type).fields
typeOf(Type).cases
typeOf(Type).typeArguments
typeOf(Type).fields.length
typeOf(Type).visibility
Type is #Attribute binding
for name in typeOf(Type).fields statement
typeOf(Type).fields[index]
for name, index in typeOf(Type).fields statement
name.name
name.type
val binding: name.type = value
generic[name.type](arguments)
Trait(name.type).function()
name.of(value)
name.of(value) is Trait binding
name.of(value) is Trait @binding
name.of(value) is const Trait binding
name.isWritable
name.visibility
name.type: constraints
Type: constraints
Type == Type
Type != Type
name is #Attribute binding
name is typeOf(Type).localName binding
match name { arms }
match name.of(value) { arms }
for name in typeOf(Type).cases statement
value is name
name.value
name.hasDefault
for name in name.fields statement
for Name in typeOf(Type).typeArguments statement
typeOf(Name).isValue
typeOf(Name).value
typeOf(Name).type
for name in typeOf(Type).functions statement
for name in typeOf(Type).methods statement
name.value(arguments)
name.of(value)(arguments)
name.isMut
for name in typeOf(Type).constants statement
for name in typeOf(Type).properties statement
for name in name.parameters statement
name.result
name.hasResult
for name in name.typeParameters statement
name.isGeneric
name.type[arguments]
name.value[arguments](arguments)
name.of(value)[arguments](arguments)
name.of(value) = value
```

```forms
Name: rec
{
	for name in list
		member
	if condition
	{
		members
	}
	"text {name.name}": member
}

Name: trait req Trait +
	for Name in list
		if condition
			Trait[Name]

for Name in list
	if condition
		Name: impl Trait
		{
			members
		}
```

## Descriptions

`typeOf(T).name` is the type's name, with its generic arguments, as a constant string. `fields.length`, `cases.length` and `typeArguments.length` count the fields, cases and generic arguments, as a `usize`. In a generic function both are worked out for each compiled copy: `typeOf(T).name` is `"Box[i32]"` in the copy for `Box[i32]`. Both, and the names, indexes and values a loop gives, can initialize a `const`, and can be holes in a constant string, as in `"{typeOf(T).name}.{field.name}"`, which is put together for each copy.

A description exists only while compiling. It can be read, but not stored in a variable, passed to a function or used when the program runs.

`==` and `!=` between two types, as in `T == Player`, are constant `bool`s that tell whether they're the same type. In a generic function they're worked out for each compiled copy. Where `==` holds, or `!=` doesn't, a type parameter or a loop's type on one side is the other side's type, so `if field.type == i32` lets `field.of(value) + 1` work.

Only records have fields and only enums have cases. Other types have none, and unions can't list their fields.

`typeOf` also describes a trait, as in `typeOf(Display)` or `typeOf(Pair[i32])`, or a trait parameter. A trait's description has only `name`, and `Display is #Attribute binding` reads a trait's attributes.

## Names

Hover and messages name these values by what they describe: `typeOf(Point)` is a `typeOf[Point]`, its fields list a `typeOf[Point].fields`, and one of its fields a `typeOf[Point].field`. Cases, type arguments, payload fields, functions and methods are a `typeOf[Color].case`, a `typeOf[Box[i32]].typeArgument`, a `typeOf[Shape].case.field`, a `typeOf[Point].function` and a `typeOf[Point].method`. Constants, properties and parameters are a `typeOf[Point].constant`, a `typeOf[Point].property` and a `typeOf[Point].parameter`. A field's type is named by its loop variable, `field.type`, so its description is a `typeOf[field.type]`. These names can't be written in code.

## Items by position

`list[k]` is the item a loop over `list` would give at position `k`, for any list: a field, case, function, parameter, type argument or anything else, with the same members, as in `typeOf(T).fields[0].name` or `args[0].value`. For a list of types, such as `typeArguments` or `modOf(m).types`, it's the type, usable wherever a type goes. `k` is a constant or the index of an enclosing loop, as in `for field, i in typeOf(T).fields`. The item can be used only where `list.length > k` is known to hold, by the same rules as other tests: inside `if typeOf(T).fields.length > 0` or `if typeOf(U).fields.length > i`, after `if args.length == 0 ret`, where the length is a constant there, as for a written type or in a generated copy, or when `k` is the index of a loop over the same list.

## Loops over fields

A `for` loop over `typeOf(T).fields` runs its body once per field, in declaration order. The loop variable stands for the field: `name.name` is its name, as a string, and `name.of(value)` is that field of `value`. An index variable counts from 0.

`name.type` is the field's type wherever a type goes: in a declaration, as a generic argument, in tests, and in `Trait(name.type)`. `typeOf(name.type)` describes it. Each compiled copy of the body uses the field's own type, and tests on `name.type` apply to it as to a type parameter.

`break`, `cont`, `ret` and labels work as in other loops, and so do [constant functions](../constant-functions.md). The loop variable can't be stored or used in a lambda.

## Field values

The body of a loop over fields is checked once, for all the fields together, so a field's value has no members. `name.of(value) is Trait binding` tests whether the field's type implements `Trait`. When it does, `binding` is the field as a value of that trait; when it doesn't, the test is false. `@binding` gives a pointer that can change the field, when the field can be changed and `value` can. Wherever the test is known to have passed, by the rules for [`is` bindings](is.md#scope-of-bindings), the field of any value is known to implement the trait.

`is const Trait` holds only when the field's type has an `impl const Trait`, so its members can be called in a constant function.

`name.of` takes a value of the described type or a pointer to one. The field follows the rules of a field written by name.

`name.type` is the field's type, and `typeOf(name.type)` describes it.

## Changing fields

`name.of(value)` is read-only. `name.isWritable` is a constant `bool`, true when the field could be changed by name where the loop is written. In the type's own members, and in a trait's default body looping over `Self`, every field can be changed. Where the test is known to have passed, `name.of(value)` can be changed and given to `@`.

A field can't be moved out of a value, unless its type is known to copy.

## Testing constraints

`Type: constraints` is a constant `bool`, true when the type meets the [constraints](constraints.md). They're written as after a type parameter's `:`, on the same line. The left side is a type, such as `T`, `Self`, `Player` or `Box[T]`, or the description of an item's type, such as `name.type`, but not `typeOf(T)`. Where a test on `name.type` is known to have passed, the field's type meets the constraints: `name.of(value)` is copied under `copy`, and a trait's members can be called on it. Where a test on `T` is known to have passed, `T` meets them: every value of type `T`, including those declared before the test, and every `T` written there.

`!` before a constraint tests that the type does not meet it. It covers only that constraint, so `T: !copy + Display` is `true` for a type that cannot be copied and implements `Display`. The constraints of a type parameter cannot use it.

A record or enum among the constraints holds when the type is that record or enum, with matching arguments, and where it holds, the type is that record or enum. In the brackets of a test, of constraints, a trait on a field's value or an attribute, a name that doesn't name anything else declares a type parameter, as in a bound. It takes the type found in that position, can take constraints, as in `Box[V: copy]`, and exists only where the test is known to have passed. A name that already names a type tests for that type, and `_` matches any argument, type or value, without naming it, with or without constraints. A declared name that's never used is a warning.

## Loops over cases

A `for` loop over `typeOf(T).cases` runs its body once per case, in declaration order. `name.name` is the case's name.

`value is name` tests whether `value` is that case. `value` can be a variable, `*` of one, or `field.of` of either. Where the test is known to have passed, `value` is known to be the case, and a loop over `name.fields` lists its payload. Each payload field works like a record field: `field.of(value)` is that payload value of `value`. Reading the payload of a value that isn't known to be the case is an error.

`name.value` is the case as a value of the enum, with every payload value set to its default. `name.hasDefault` is a constant `bool`, true when every payload type has a default. `value` can be used where `hasDefault` is known to hold, and anywhere for an enum without payloads: a concrete one, or a type parameter with the `enum` constraint. A variable that starts as `name.value` is known to be the case until it's assigned again, given to `@` or passed to a `mut` parameter. Changing it inside a loop that reads its payload is an error.

## Loops over type arguments

A `for` loop over `typeOf(T).typeArguments` runs its body once per generic argument. Arrays list their element type and length, and pointers their target type. The loop variable is the argument, named like a type parameter, and `typeOf(Name)` describes it. `typeOf(Name).isValue` is a constant `bool`, true for a value argument. Where it's known to hold, `typeOf(Name).value` is the value, an integer that takes the type its context needs, as a literal does, and `typeOf(Name).type` is the value parameter's type, wherever a type goes. Where it's known not to hold, `Name` can be used as a type, and elsewhere that's an error.

## Loops over functions and methods

A `for` loop over `typeOf(T).functions` runs its body once per static function, and one over `typeOf(T).methods` once per method, in declaration order. Functions that take `own self`, operators, constructors and destructors aren't listed, and neither is anything code at the loop couldn't call by name, unless it has an attribute. `name.name` is the function's name, and `name.type` is its type without the receiver.

The function's type is checked once for every function, so it can be called only where a constraint test such as `name.type: fun[i32 -> i32]` is known to have passed. Then `name.value` is the static function as a value of that type, and `name.of(value)(arguments)` calls the method on `value`. A function type without a result, such as `fun[]`, also holds for functions that return something, and the result is discarded. `name.of(value)` can only be called, never stored.

`name.isGeneric` is a constant `bool`, true for a generic function, and a loop over `name.typeParameters` runs once per type or value parameter, with `name`, `isValue`, and `type` for a value parameter. A constraint test on a generic function's own type is false. `name.type[arguments]` describes the function with those type arguments, and a constraint test on it holds only when they meet its constraints and the call fits; inside it, `name.value[arguments](...)` and `name.of(value)[arguments](...)` call that instance. Type arguments are always written. Calling a listed function isn't possible in a constant function.

`name.isMut` is a constant `bool`, true for a `mut self` method. `value` must be a place that can be changed, except where `name.isMut` is known to be false, by the same rules as other tests, as in the `else` of a test or after `if name.isMut cont`. There, `value` can be anything, a value behind an `imm` included.

## Constants, properties and parameters

A loop over `typeOf(T).constants` runs once per constant of the type, and `name.value` is that constant. A loop over `typeOf(T).properties` runs once per property that can be read, leaving out static properties and setters without a getter. `name.of(value)` calls the getter and is a value, not a place. Where `name.isWritable` is known to hold, `name.of(value) = x` calls the setter, and `value` must be a place that can be changed. A loop over `name.parameters` of a function or method runs once per parameter, without the receiver, and `length` counts them. Each item has a `name`, a `type` and attributes.

## Attributes

`name is #Attribute binding` tests whether a field or case has an attribute of that type, and names its value, read-only. A generic attribute's arguments can declare names, as in `name is #Cases[C] cases`, by the rules for constraint tests. `name is #Attribute` only tests. `T is #Attribute binding` and `name.type is #Attribute binding` read the attributes of a type. [Attributes](attributes.md) covers how they're written.

## Visibility

`name.visibility` is how a field, function, method, property or constant was written, and `typeOf(T).visibility` how a type or trait was. The value is a constant of the built-in enum `visibility`, whose cases are `private`, `module`, `project` and `public`. A member without a keyword is `public`, and a declaration of a module without one is `project`. A `pvt set` field has the visibility it's read with. Cases, parameters and type arguments have no visibility.

`visibility` and its cases aren't reserved: a declaration with one of those names hides it.

## `match`

`match` takes a field, a case, a type or a field's value. Its arms are attributes written with `#`, as in `#Range range =>`, traits for a field's value, and types and traits for a type, as in `i32 =>` and `Display =>`, which narrow the type in their arm as `==` and a constraint test do. Arms are tested in order: the first one that holds runs. A `match` expression needs an `else`. Bindings, `@` and guards work as with `is`.

## Generated declarations

A `for` or `if` among the members of a record, enum, trait or `impl` block, in a trait's `req` list, or between a module's declarations, writes out what it holds once for each item, or once if its constant condition holds. Any list can generate, `for field, i in` gives the item's index, and an `if` can have an `else` or `else if`. A string in a member's or case's name position names it, and `field.type` is the field's type wherever a type goes. Each copy is a loop body whose item is known: the item's members, tests and attribute bindings work as in a loop, and the bindings of an enclosing `if` are in scope. A template is checked once as written, even when it makes no copies, with its items standing for any item as in a loop body and each branch of an `if` checked under its condition. Then each copy is checked like written code, except that an `if` whose condition is a constant in a copy is checked as the branch it takes. While the template as written has errors, its copies report none. An error in only some copies names their items. Warnings and hints about how the code is written appear only when every copy has them; warnings about what a copy does appear for the copies that have them.

In a generated function, `...f.parameters args` copies a listed function's parameters, with their names, types and defaults. `f.hasResult` is a constant `bool`, true when the function has a result. `f.result` is its result type, as the result after `->`, where a function without one gives no result, and elsewhere only where `f.hasResult` is known to hold. The same goes for using the value of a call through `f.value` or `m.of(value)`, except as the result of a function whose result is written `-> f.result`, which forwards it. In the body, `...args` passes them on in a call, `args.length` counts them, and a loop over `args` gives each one's `name`, `type`, attributes and `value`, the parameter itself, which can be read but not changed. Written parameters can come before or after the copied ones, and the name after the list is optional. `...args` can always be passed back to the function it was copied from, as in `f.value(...args)` or `m.of(value)(...args)`. Passing it to anything else needs a test first: `args.fit(g)` is a constant `bool`, true in the copies whose parameters `g` accepts, and lets `g(...args)` through, however that function is named there; a test of the function's shape, such as `f.type: fun[i32, i32 -> i32]`, lets `...args` through wherever those types fit and gives `args[k].value` its type.

`[...f.typeParameters ps]` copies a generic function's or `genericTypes` item's type parameters into a generated declaration's brackets, with their names and constraints, and `...ps` passes them on in brackets, as in `f.value[...ps](...args)` or `box.type[...ps]`. Splicing a generic function's parameters needs its type parameters spliced in the same header. An instance whose arguments are exactly such a copy fits by construction and needs no test. As the target of an `impl`, `box.type[...box.typeParameters ps]: impl Trait` implements the trait for every instance of the listed type.

A name after a computed name, as in `"{field.name}s" items: array[field.type, 4]`, is a local name usable inside the template: in each copy, `self.items` is that copy's member. Every kind of generated declaration can have one, enum cases, trait members and a module's functions, variables and types included, and it's written wherever the real name would be. It reaches only members of the template's own type, and parameters and local variables hide it. A generated type can have templates of its own, also over its own type parameters. A declaration's templates see the members written in it and everything other declarations generate. Declarations are expanded in the order their templates read each other, whether they ask for a type's members, its size, whether it can be copied, its traits or the value of a constant. Templates that read each other's output in a cycle are an error, and so is a template that asks for the size of its own type or whether that type can be copied. In a trait, a list or condition can't depend on `Self`, since every implementer has the same members; member types can. In a generic record or trait, a template over the type's parameters gives each instance its own fields, functions, constants, `val`s, properties and constructors, a generic `impl` block's template gives it whatever the block can declare, a generic enum's template gives it cases, and a generic trait's `req` template gives each instance its requirements, all checked once with stand-ins; a generic impl of such a trait is checked for each instance where it's used. The attributes of a generated member are worked out for each copy.

`name is typeOf(Type).localName binding` holds where the type generated a member with that local name for the item, and `binding` describes the member, as the variable of a loop over its list does. It works for the fields, constants, functions, methods, properties and cases a template generates, in functions and in the templates of other types. The member's declared type and the conditions of its template are known without another test. The local name has to be declared once in the type, in a template with one loop, and the member has to be visible where the test is.

While a type parameter is unknown, a type with generated fields follows the rules it would with those fields written out. It can't be built field by field, `Type[T]()` needs every field to have a default, and a value whose generated fields could own something is moved when it's passed on. A constructor sets the generated fields in a loop over the template's list that tests for their local name, or in a loop over the type's own fields, and the loop has to set the field for every item that has one.

[Generating declarations](../type-metadata.md#generating-declarations) has examples.

## Private fields

A loop lists only the fields readable where it's written, and `length` counts the same ones. `pvt` fields are listed in the type's own members and in a trait's default body looping over `Self`, and `mod` fields in the type's module. A loop over a type parameter's fields lists the fields readable in its own module, whatever the type. A field, function, property or constant with an attribute is listed everywhere, and can be read, called and changed through metadata as if it were public.

## Diagnostics

| Message | Cause |
| --- | --- |
| Cannot use 'typeOf[Point]' at run time | A description is stored, passed on or used as a value. |
| Cannot use 'typeOf[Point].field' at run time | A loop variable is stored, passed on or used as a value. |
| Cannot list the fields of unions | `fields` is used on a union. |
| Cannot use 'value' outside a test of 'hasDefault' | `value` is used on a case that might have a payload without a default. |
| 'Point' isn't an enum | `value` is used on a case of a type that isn't an enum. |
| 'value' might not be 'case' | A payload is read from a value not known to be the case. |
| Cannot change 'result' in a loop that reads its payload | A variable known to be a case is changed in a loop that reads its payload. |
| Cannot use 'field' in lambdas | A lambda uses a loop variable or a value whose type is a field's type. |
| Cannot change 'field.of(*target)' | A field is changed or given to `@` outside a test of `isWritable`. |
| Cannot change 'fixture' | `name.of(value)` is called on a value that can't be changed, where `isMut` isn't known to be false. |
| Cannot use 'typeOf(A).value' outside a test of 'isValue' | `value` or `type` of a type argument is used where it might be a type. |
| Cannot use 'A' as a type outside a test of 'isValue' | A type argument is used as a type where it might be a value. |
| Cannot call a value of type 'function.type[i32]' | An instance of a generic function is called outside a constraint test on it. |
| Cannot use 'method.of' outside a call | `name.of(value)` of a method or property is used without a value. |
| Cannot change 'property.of(*target)' | A property is written outside a test of `isWritable`. |
| Cannot call a value of type 'function.type' | A function from a loop is called outside a constraint test on its type. |
| Cannot move parts out of values of type 'T' | After a test such as `T == Letter`, a field that can't be copied is moved out of a value whose type is still written `T`. |
| Cannot move values out of 'T' | A field whose type isn't known to copy is moved out of a value. |
| This match doesn't handle every value of 'typeOf[Point].field' | A `match` expression on a description has no `else`. |
| 'value' isn't a type description | The left side of a constraint test isn't a type or a description of one. |
| Cannot test 'typeOf(T)' | A test, `match` or comparison is written on `typeOf(T)` instead of on `T`. |
| Cannot test 'trait' | A constraint test uses `trait`. |
| Expected a constraint | Nothing follows a constraint test's `:` on its line. |
| Cannot use 'const' in this pattern | `const` is used in a pattern other than a trait test on a field's value. |
| Cannot convert type 'Other' to 'Point' | `of` is given a value of another type. |
| Cannot change attributes | An attribute test uses `@`. |
| Expected a type | A test on a field names something other than a type, or takes it apart with parentheses. |
| Expected '#' | An attribute test on a type, field, case or other item leaves out the `#`, as in `field is Range`. |
| 'R' is never used | A test declares a name that nothing uses, which is a warning. Often the name is a misspelled type. |
| Cannot bind names to types | A type or trait arm of a `match` on a type has a name after it. |
| 'value' has no attributes | An attribute test, `is #Attribute` or a `#` arm, is written on a value rather than on a type or an item. |
| Cannot generate declarations from 'Self' | A trait's generated declaration has a list or condition that depends on `Self`. |
| Generated declarations depend on themselves | Templates read each other's generated declarations in a cycle, or a type's own template tests for a member the type generates, asks for the type's size or asks whether the type can be copied. |
| The condition must be a constant | The `if` of a generated declaration depends on something known only at run time. |
| Cannot leave fields uninitialized | A constructor skips a generated field that has no default, or its loop can skip an item that has one. |
| No constructor for 'Soa[T]' accepts these arguments | A type with generated fields is built field by field where `T` is unknown. |
| Cannot generate this declaration from type parameters | A template over a type's parameters holds something its owner can't generate per instance, such as a constructor in a trait. |
| Cannot generate 'else' cases | A generated case of an `enum match` is its `else` case. |
| 0 is listed more than once in 'Codes[Player]' | Two cases of an `enum match` instance list the same value. |
| The value of 'speed' overflows | A generated case's value overflows for one instance. |
| 'Codes[Player]' needs an 'else' case | An `enum match` instance's values don't cover its type and it has no `else` case. |
| 'xs' is declared more than once in 'Soa[Pair]' | Two of an instance's members have the same name. |
| 'count' names more than one member | A local name is also another local name or the name of a written member. |
| 'Player' generates no members named 'changed' | `is typeOf(Player).changed` uses a name that isn't a local name in the type's templates. |
| 'changed' names more than one member of 'Player' | `is typeOf(Player).changed` uses a local name that the type's templates declare more than once. |
| Cannot pair with 'changed': its template has more than one loop | `is typeOf(Player).changed` uses a local name from a template inside another loop, or from one without a loop. |
| Cannot pair with 'label': 'typeOf' doesn't list it | `is typeOf(Player).label` uses the local name of a member no list has, such as a static property. |
| Cannot use '@' in this pattern | A test for a generated member puts `@` before the name it binds. |
| Cannot generate requirements from type 'integer literal' | A generated requirement's list isn't a list of items. |
| 'a-x' is not a valid name | A computed name isn't a name. |
| Expected a trait | A generated requirement is something other than a trait. |
| Cannot generate imports | A `use` is inside a generated declaration. |
| Cannot generate 'ext' blocks | An `ext` block is inside a generated declaration. |
| Cannot use 'typeOf(T).fields[0]' outside a test of 'typeOf(T).fields.length' | An item is used where the list might be too short. |
| 'typeOf(Player).fields' has no item 3 | A constant position is past the end of a list whose length is known. |
| List indexes must be constants | A position isn't a constant. |
| 'typeOf(Player).fields' takes one index | `[]` on a list has more than one position. |
| Cannot use 'f.result' outside a test of 'f.hasResult' | A listed function's result type is used where it might have none. |
| Cannot use the result of 'f.value' outside a test of 'f.hasResult' | A call's value is used where the listed function might have no result. |
| Cannot splice the parameters of a generic function without its type parameters | `...f.parameters` copies a generic function's parameters into a header that doesn't splice `f.typeParameters`. |
| Cannot splice parameters outside generated declarations | `...list` is in the parameters of a written function. |
| Cannot splice 'f.name' | What follows `...` isn't a function's `parameters`. |
| Cannot pass 'args' to 'g' outside a test of 'args.fit(g)' | Copied parameters are passed to a function other than the one they came from, without a test. |
| 'fit' takes one function | `args.fit` is given something other than a function's name. |
| Cannot splice the parameters of variadic functions | The listed function takes a variable number of arguments. |
| Cannot splice parameters in declarations generated from type parameters | `...list` is in a template over a generic type's parameters. |

## See also

- [Type metadata](../type-metadata.md) in the guide
- [Attributes](attributes.md), [`for`](for.md), [`is` and patterns](is.md), [Visibility](visibility.md)
