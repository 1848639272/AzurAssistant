# Kibo screenshot regression checks

Run on Windows with the SDK specified in `global.json`:

```powershell
dotnet run --project tests/AzurAssistant.Tests --configuration Release -- "main-menu-zh-tw.png" "level-intro-zh-tw.png"
```

Supply full 16:9 screenshots of the traditional Chinese main menu (with the commission button visible) and the level intro (with 點擊任意處關閉 visible). The harness normalizes them to 1920×1080, uses the production WPF decoder, OpenCV matcher, manifest and page detector, and checks both positive recognition and cross-screen/blank negatives. It also checks legacy layouts and missing locale resources. Full screenshots are not committed because they may contain account identifiers.

This does not replace an in-game check of input delivery, delayed intros, dropped clicks, or the remaining traditional Chinese screens.
