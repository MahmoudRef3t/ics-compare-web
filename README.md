# ICS COMPARE - Web

A web app that compares the schema of two SQL Server databases and generates the script that makes the target match the source.

**Schema only.** It never reads table data, never compares rows and never scripts data.

## Status

Design stage. Nothing is built yet: this repository holds the specification until the screen design is approved. No application code is committed before that.

## Stack

C# / ASP.NET Core MVC (.NET 8), server-rendered Razor views. English UI only.

## Documents

- [SPEC.md](SPEC.md) - what version 1 compares, how a large database is read without hanging, how differences are shown, how the sync script is generated and run, how the two databases are connected to, and what is out of scope.

## How it is measured

`.github/workflows/measure.yml` starts a real SQL Server 2022 in the runner, creates two fixture databases from `tests/sql`, runs the engine against them and posts the measured report as an issue and as a build artifact. The password for that throwaway container is generated inside the job; nothing is committed.

`tests/IcsCompare.Harness` is the same run you can do locally: point `MSSQL_CS` at any SQL Server `master` database and run `dotnet run --project tests/IcsCompare.Harness`. It measures the counts phase and the read phase, checks every planted difference, applies the generated script to the broken copy, and requires the second compare to come back clean.
