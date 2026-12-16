# ICS COMPARE - Web

A web app that compares the schema of two SQL Server databases and generates the script that makes the target match the source.

**Schema only.** It never reads table data, never compares rows and never scripts data. Everything it reads comes from the server's catalogs.

## Status

Working app. The screen is built and runs end to end against real servers: connect both sides, pick a database on each, compare, read the differences, review the script, run it on the target.

What is proven where:

- The engine, the script generator and the guard rails are covered by `tests/IcsCompare.Tests` (44 unit tests) and by the measured harness below.
- A real connect, a real login failure and a real rollback against a live SQL Server are exercised by the CI workflow, which starts SQL Server 2022 in the runner.

## How to run it

Needs the .NET 8 SDK. No database is needed to look at the app; it starts with an empty screen.

```bash
unzip ics-compare-web.zip
cd ics-compare-web/src/IcsCompare.Web
dotnet run
```

Then open the address it prints (by default http://localhost:5000).

On first load you get one surface: a source chip on the left, a target chip on the right and an arrow between them. Click either chip and the card that opens holds the server, login and password fields; Connect lists that server's databases and you pick one from the list. Do the same on the other side, then press Compare. The differences appear on the left, the script on the right, and the two definitions of the selected object sit underneath, line for line, with the changed lines marked.

To look at it with sample data instead of a server, start it with demo mode on and open the page with `?demo=1`:

```bash
ICSCMPARE_DEMO=1 dotnet run
# then open http://localhost:5000/?demo=1
```

Sample data is labelled **SAMPLE DATA** on screen. It never touches a real server.

### Passwords

A password is only kept when **Save password** is ticked, and it is encrypted at rest with ASP.NET Core Data Protection in `App_Data` on the machine running the app. It is never written to the repository, to a log or to the browser. Untick it and nothing is stored.

## Stack

C# / ASP.NET Core MVC (.NET 8), server-rendered Razor views with plain JavaScript on top. English UI only. The comparison engine reads both schemas through `Microsoft.Data.SqlClient`, compares them in memory and generates the sync script server-side.

## Documents

- [SPEC.md](SPEC.md) - what version 1 compares, how a large database is read without hanging, how differences are shown, how the sync script is generated and run, how the two databases are connected to, and what is out of scope.

## How it is measured

`.github/workflows/measure.yml` starts a real SQL Server 2022 in the runner, creates two fixture databases from `tests/sql`, runs the engine against them and posts the measured report as an issue and as a build artifact. The password for that throwaway container is generated inside the job; nothing is committed.

`tests/IcsCompare.Harness` is the same run you can do locally: point `MSSQL_CS` at any SQL Server `master` database and run `dotnet run --project tests/IcsCompare.Harness`. It measures the counts phase and the read phase, checks every planted difference, applies the generated script to the broken copy, and requires the second compare to come back clean.
