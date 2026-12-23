# LiveAgent

用 `gemini-4-live` 看螢幕影格操作 Windows 11 電腦。C#／.NET 10。

## 何時讀哪一份

- 改程式前：[docs/architecture.md](docs/architecture.md)、[docs/features.md](docs/features.md)。
- 改變做法或實測後：[docs/decisions.md](docs/decisions.md)。
- 給新加入工程師的教學：[docs/guide.md](docs/guide.md)。流程、分層或 HUD 狀態改變時同步更新。

改到文件描述的行為時，文件與程式放在同一個 commit。

## 檢查

`dotnet build`、`dotnet test`；動到 `LiveAgent.Windows` 或 `LiveAgent.App` 時另跑 `dotnet run --project src/LiveAgent.Cli -- selftest`（會控制滑鼠，電腦需解鎖）。

## 限制

- M0～M3 程式已完成但未用真實 API 驗收；M0 各項全部通過前，不再擴充功能（例外：M3 是使用者 2026-12-22 無法實測時要求先做的；M4 是使用者 2026-12-23 要求的）。
- 不修改 `d:\SideProject\Deskmate`；需要的程式複製進來。
- API Key 只來自環境變數 `GEMINI_API_KEY` 或 DPAPI 加密的 `key.bin`，不寫入日誌。
