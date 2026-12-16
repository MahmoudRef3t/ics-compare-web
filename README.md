# ICS COMPARE - Web

A web app that compares the schema of two SQL Server databases and generates the script that makes the target match the source.

**Schema only.** It never reads table data, never compares rows and never scripts data.

## Status

Design stage. Nothing is built yet: this repository holds the specification until the screen design is approved. No application code is committed before that.

## Stack

C# / ASP.NET Core MVC (.NET 8), server-rendered Razor views. English UI only.

## Documents

- [SPEC.md](SPEC.md) - what version 1 compares, how a large database is read without hanging, how differences are shown, how the sync script is generated and run, how the two databases are connected to, and what is out of scope.
