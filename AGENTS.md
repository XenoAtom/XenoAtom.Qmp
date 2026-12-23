# XenoAtom.Qmp

A library for .NET that controls QEMU with its machine protocol (QMP).

Paths/commands below are relative to this directory.

## Orientation

- Library: `src/XenoAtom.Qmp/`
- Tests: `src/XenoAtom.Qmp.Tests/` (MSTest). `MockQmpServer` is a QEMU that says what the test wants. `LiveQemuTests` use a real one.
- NativeAOT: `src/XenoAtom.Qmp.AotSmoke/` uses the whole library, published with NativeAOT in the CI
- Sample: `samples/HelloQmp/` controls a real QEMU, also in the CI with NativeAOT
- Package check: `dotnet run eng/PackageTest.cs` packs the library and uses it in a project outside of this folder
- Logo: `img/`. The SVG says how to export the PNG.
- Docs to keep in sync with behavior: `readme.md` and the docs under `doc/`

## Build & Test

```sh
# from the project root (this folder)
cd src
dotnet build -c Release
dotnet test -c Release
dotnet test -c Release -p:QmpRuntimeAsync=false
```

All tests must pass and docs must be updated before submitting.

The tests with a real QEMU are inconclusive when there is no `qemu-system-x86_64`, in the `PATH` or in its usual folder on Windows. With `QMP_LIVE_TESTS=1` they fail instead.

## Contribution Rules (Do/Don't)

- Keep diffs focused; avoid drive-by refactors/formatting and unnecessary dependencies. The library has no dependency.
- Follow existing patterns and naming; prefer clarity over cleverness.
- New/changed behavior requires tests; bug fix = regression test first, then fix.
- All public APIs require XML docs (avoid CS1591) and should document thrown exceptions.

## What QEMU sends has limits

- One call never disturbs another one: a call that is cancelled, or that QEMU refuses, leaves the connection as it is.
- Nothing that arrives takes memory without a limit, also when nobody reads the events.
- Data that is not QMP ends the connection with a `QmpProtocolException`. No other exception of the reader reaches the program.
- What this library says about QEMU was seen with a real QEMU, and a live test keeps it true.

## Tests

- Never wait a fixed time. Wait for the effect, with a generous limit in real time.
- A test that fails once has a cause. A green repetition does not explain it.
- Each QEMU of a test has a connection of its own, so the tests can run at the same time.

## C# Conventions (Project Defaults)

- Naming: `PascalCase` public/types/namespaces, `camelCase` locals/params, `_camelCase` private fields, `s_camelCase` private static fields, `I*` interfaces.
- Style: file-scoped namespaces; `using` outside namespace (`System` first); `var` when the type is obvious.
- Nullability: enabled — respect annotations; use `ArgumentNullException.ThrowIfNull()`; prefer `is null`/`is not null`; don't suppress warnings without a justification comment.
- Exceptions: validate inputs early; throw specific exceptions (e.g., `ArgumentException`/`ArgumentNullException`) with meaningful messages.
- Async: `Async` suffix; no `async void` (except event handlers); use `ConfigureAwait(false)` in library code; consider `ValueTask<T>` on hot paths.

### No spans in a method with an `await`

`net11.0` compiles with runtime async (`src/Directory.Build.targets`). The compiler of SDK 11.0.101 does not report a `Span<T>` that is used after an `await` ([roslyn#86469](https://github.com/dotnet/roslyn/issues/86469)): the program compiles, and the content of the span is lost. The build with `-p:QmpRuntimeAsync=false` reports it as `CS4007`.

## Performance / AOT / Trimming

- No reflection and no warnings about trimming or NativeAOT.
- Use `sealed` for non-inheritable classes; prefer `ReadOnlySpan<T>` for data that is only read.

## API Design

- Follow .NET guidelines; keep APIs small and hard to misuse. A type that only the library needs is internal.
- A method for a command has the name of the command: `system_powerdown` is `SystemPowerdownAsync`.
- Prefer overloads over optional parameters (binary compatibility); consider `Try*` methods alongside throwing versions.
- Mark APIs `[Obsolete("message", error: false)]` before removal once stable (can be skipped before 1.0.0).

## Git / Pre-Submit

- Commits: commit after each self-contained logical step; imperative subject, < 72 chars; one logical change per commit; reference issues when relevant; don't delete unrelated local files.
- Commit subjects must start with a dotnet-releaser autolabel prefix: `Breaking Change`, `Add`, `Fix`/`Bugfix`, `Enhance`/`Refactor`, `Improve Perf`, `Add`/`Improve`/`Fix`/`Update` followed by `ci`/`doc`/`test`/`example`/`translation`/`accessibility`, or `Update Depend...`/`Bump <dependency>` for dependencies. Put any GitHub issue reference at the end in parentheses, e.g. `Fix parser error (#18)`.
- A push to `main` builds and tests, except when it changes only `readme.md`, `doc/`, `img/` or `.alta/`.
- A version tag on the newest commit of `main` publishes the package: `git tag 1.2.3 && git push origin 1.2.3`. Both jobs of its CI run must be green before: the one that publishes does not wait for the other one. Push nothing to `main` until its run has ended: dotnet-releaser refuses a commit that is no longer the newest one of the branch.
- Checklist: each self-contained step is committed; build+tests pass; docs updated if behavior changed; public APIs have XML docs; changes covered by unit tests.
