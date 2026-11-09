@echo off
rem Runs FlyPatch's tests (Tests/Program.cs). Needs SwarmUI built once (src/bin/live_release). Pass --verbose to list every check.
cd /d "%~dp0"
dotnet run --project Tests/FlyPatch.Tests.csproj -- %*
