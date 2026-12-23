# LiveAgent

用 `gemini-4-live` 看螢幕影像，一步一步操作 Windows 11 電腦。目前是可行性驗證階段，尚未用真實 API 驗收。

視窗版是常駐的 HUD：打字，或按住 `F7`／麥克風鈕說出要做的事。任務失敗時 Gemini 會依紀錄說明原因。任務中按住 `F7`（或短按改打字）可補充或更改指示。詳見 [docs/features.md](docs/features.md) 的 M4。

需要 .NET 10 SDK。以下指令在專案根目錄執行，期間不要操作電腦，按 Esc 可停止。

```powershell
dotnet build
$la = "src\LiveAgent.Cli\bin\Debug\net10.0-windows10.0.22000.0\LiveAgent.Cli.exe"

& $la key                 # 1. 貼上 Gemini API Key（加密儲存）
& $la selftest            # 2. 本機檢查，不連線
& $la probe connect       # 3. 確認 Key 與連線可用，約 10 秒
& $la probe grounding     #    座標準確度
& $la probe accuracy      #    以真實按鈕事件比較座標與元素 ID
& $la probe freshness     # 4. 動作後是否讀到新畫面
& $la probe tokens        # 5. 額度計算方式，最多 4 分鐘
& $la probe endurance     # 6. 連續 15 分鐘，含斷線
# 或用 & $la probe all 依序執行 3～6，遇到未通過就停，最後印出結果摘要
& $la run "在小算盤計算 123*456"             # 7. 試行，不操作電腦
& $la run "在小算盤計算 123*456" --execute   # 8. 實際操作

# 視窗版：功能相同，確認時按 F8 同意、F9 拒絕
& "src\LiveAgent.App\bin\Debug\net10.0-windows10.0.22000.0\LiveAgent.App.exe"
```

實測失敗時，請保留 `%APPDATA%\LiveAgent\probes\` 的紀錄檔：內含完整的收發訊息（影像、聲音與續接代碼已移除，不含 API Key）。

`selftest` 若只有小條、光框或確認按鈕的項目失敗，只影響視窗版，仍可繼續實測與使用主控台版。實體 F8／F9 需手動試：展開選單後按 F8，選單不應收起。

`grounding` 與 `freshness` 通過時會把最佳設定寫入 `%APPDATA%\LiveAgent\settings.json`。通過條件見 [docs/features.md](docs/features.md)。

想了解架構與流程，從 [docs/guide.md](docs/guide.md) 開始。

畫面會傳給 Google；免費層內容會用於改進產品。執行前請關閉含個人或機密資料的視窗。
