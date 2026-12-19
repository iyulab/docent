# Contributing to docent

## Sign the contributor license agreement

A pull request can only be merged once its author has signed the contributor license agreement. Read
[CLA.md](CLA.md), then add one file to your own pull request: `.github/cla/v1/<your-lowercase-github-login>.md`.
The `CLA` check on the pull request tells you if it is missing. Signing once covers your later contributions.

## Build and test

Building the repository takes the SDK version in `global.json`.

```sh
dotnet build Docent.slnx
dotnet test --solution Docent.slnx
```

The tests run the same suite on SQLite and on PostgreSQL, and need Docker for the latter. Warnings are errors, and
every public member carries XML documentation.

A change in behavior comes with a test that fails without it. A test about records or searches belongs in the shared
suite, so that it runs on both stores.

## What fits

docent knows nothing about the programs that use it. A collection, its attributes and their meaning belong to the
caller, and everything about where an instance runs belongs in the connection string. A feature that needs docent to
know one particular application does not fit.

Open an issue first for anything that changes the public API or the stored format, or that adds a dependency.
