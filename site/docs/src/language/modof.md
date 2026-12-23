# `modOf`

`modOf` describes a module while compiling: its name, its functions, constants, variables and types, and the modules nested in it.

```celvi group=lead file=main.ce
~ mod example
~
~ use std.io.printLine
~
main: fun
{
	for function in modOf(shapes).functions
		printLine("{function.name}: {function.parameters.length} parameters")

	for T in modOf(shapes).types
		printLine("{typeOf(T).name}: {typeOf(T).fields.length} fields")
}
```

```celvi group=lead file=shapes.ce
mod shapes

Square: pub rec
{
	side: f32
}

area: pub fun(square: Square) -> f32 => square.side * square.side
scale: pub fun(square: Square, factor: f32) -> Square => Square(square.side * factor)
```

```output
area: 1 parameters
scale: 2 parameters
Square: 1 fields
```

## Syntax

```forms
modOf(module)
modOf(mod.module)
modOf(mod)
modOf(module) == modOf(module)
modOf(module).name
modOf(module).path
modOf(module).functions
modOf(module).constants
modOf(module).variables
modOf(module).types
modOf(module).modules
for name in modOf(module).variables statement
name.value
name.isWritable
for Name in modOf(module).types statement
for name in modOf(module).modules statement
```

## Descriptions

`modOf(module)` takes a module's name as code writes it, including the shortened names of nested modules and `mod.` to start from the top of the module tree. `modOf(mod)` describes the top of the tree itself. A description exists only while compiling, as with [`typeOf`](typeof.md). `name` is the last part of the module's name, such as `strings` for `tests.strings`, and `path` is the full name; both are empty for `modOf(mod)`. `==` and `!=` between two module descriptions tell whether they describe the same module, as a constant.

## Lists

Each list is a `for` loop's source, and each has a `length`.

- **`functions`:** the module's functions, with the members of the items of `typeOf(T).functions`: `name`, `type`, `value`, `parameters`, `typeParameters`, `isGeneric`, `visibility` and attributes.
- **`constants`:** the module's constants, with `name`, `type`, `value`, `visibility` and attributes.
- **`variables`:** the module's variables, with `name`, `type`, `visibility` and attributes. `name.value` is the variable itself. It can be read anywhere, and changed where `name.isWritable` is known to hold, which needs a `var` that code at the loop could change.
- **`types`:** the module's records and enums without type parameters. The loop variable is the type, named like a type parameter: `typeOf(T)` describes it, and it can be used wherever a type can, as in `run[T]()` or `var value: T`.
- **`traits`:** the module's traits without type parameters. The loop variable is the trait, named like a [`trait` parameter](../trait-objects.md#trait-parameters): `T: K` tests a type against it, `dyn[K]` and `match` arms take it, and `typeOf(K)` gives its name.
- **`genericTypes`** and **`genericTraits`:** the module's records and enums, and its traits, that have type parameters. Each item describes the declaration, with `name`, `visibility`, attributes and `typeParameters`, and `name.type[arguments]` is an instance. A constraint test on an instance holds only when the arguments fit the declaration, in number, kind and constraints, and the instance can be used as a type only where such a test is known to have passed. In constraints, as in `T: box.type[V]` or `T: holder.type[i32]`, an instance needs no test first, and a name in its brackets that doesn't name anything else is declared, as in other tests.
- **`modules`:** the modules nested directly in it, in order of their names. The loop variable describes a module as `modOf` would.

A list holds what code at the loop could name, as for a type's members, along with every declaration that has an attribute. Functions, constants, variables, types and traits are in order of their projects, libraries before the program, then of their files' paths, then of their place in a file. External functions and variables and operators aren't listed. `types` and `traits` leave out generic declarations, which `genericTypes` and `genericTraits` list.

## Attributes

Functions, constants, variables and traits at the top of a module take attributes on the line before, and the parameters of those functions before their names. `name is #Attribute binding` reads them as for a type's members.

## Diagnostics

| Message | Cause |
| --- | --- |
| 'shapes' is not a module | `modOf` names something other than a module, such as a variable that hides it. |
| Cannot use 'modOf[shapes]' at run time | A description is stored, passed on or used as a value. |
| Cannot change 'variable.value' | A variable is changed where `isWritable` isn't known to hold. |
| 'box.type' needs generic arguments | A generic declaration's `type` is used without arguments. |
| Cannot use 'box.type[i32]' outside a test of it | An instance is used as a type where no test on it is known to have passed. |

## See also

- [Type metadata](../type-metadata.md#modules) in the guide
- [`typeOf`](typeof.md), [`mod`](mod.md), [Attributes](attributes.md), [Visibility](visibility.md)
