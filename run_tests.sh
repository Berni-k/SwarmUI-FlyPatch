#!/usr/bin/env bash
# Runs FlyPatch's tests (Tests/Program.cs). Needs SwarmUI built once (src/bin/live_release). Pass --verbose to list every check.
cd "$(dirname "$0")"
dotnet run --project Tests/FlyPatch.Tests.csproj -- "$@"
