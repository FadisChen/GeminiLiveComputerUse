# LiveAgent

用 `gemini-4-live` 看螢幕影像，一步一步操作 Windows 11 電腦。目前是可行性驗證階段，尚未用真實 API 驗收。

需要 .NET 10 SDK。以下指令在專案根目錄執行，期間不要操作電腦，按 Esc 可停止。

```powershell
dotnet build
$la = "src\LiveAgent.Cli\bin\Debug\net10.0-windows10.0.22000.0\LiveAgent.Cli.exe"

& $la key                 # 1. 貼上 Gemini API Key（加密儲存）
& $la selftest            # 2. 本機檢查，不連線
& $la probe grounding     # 3. 座標準確度
& $la probe freshness     # 4. 動作後是否讀到新畫面
& $la probe tokens        # 5. 額度計算方式，最多 4 分鐘
& $la probe endurance     # 6. 連續 15 分鐘，含斷線
& $la run "在小算盤計算 123*456"             # 7. 試行，不操作電腦
& $la run "在小算盤計算 123*456" --execute   # 8. 實際操作
```

`grounding` 與 `freshness` 通過時會把最佳設定寫入 `%APPDATA%\LiveAgent\settings.json`。通過條件見 [docs/features.md](docs/features.md)。

畫面會傳給 Google；免費層內容會用於改進產品。執行前請關閉含個人或機密資料的視窗。
