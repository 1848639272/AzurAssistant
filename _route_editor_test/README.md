# Route editor regression checks

Run on Windows with the .NET 10 SDK:

```powershell
dotnet run --project _route_editor_test/RouteEditorTest.csproj -c Release
```

The checks cover route geometry, map/floor/coordinate-version isolation, teleport boundaries and landing points, zoom anchoring, request cancellation, recording-session ownership, stopped or stale results, list/preview selection, coordinate edits, and the fixed full-map preview layout at normal and minimum window sizes.

Game capture and input use synthetic adapters. The WPF window loads the existing application theme and route backgrounds while startup actions are disconnected. Logs and rendered evidence are written under the ignored `artifacts/route-editor-tests` directory.
