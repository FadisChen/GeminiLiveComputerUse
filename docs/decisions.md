# LiveAgent 決定與實測

## 決定（2026-12-22）

| 決定 | 理由 | 重新考慮的條件 |
|---|---|---|
| 模型用 `gemini-4-live`，ID 為設定項 | 免費層 RPM／RPD「Not set」；`gemini-live-1` 只有 5 RPM、20 RPD | `gemini-live-1` 免費額度提高，或改用付費層 |
| 視覺為主＋UIA 輔助 | 可操作自繪 UI；UIA 提供點擊校正與安全判斷 | `grounding` 未達標 |
| ~~只用文字下指令~~（2026-12-23 改為語音與文字） | 原理由：先驗證操作能力 | — |
| 模型語音由設定決定是否播放，預設只報告結果 | 使用者 2026-12-22 要求；模型本來就只輸出聲音 | 全程播放明顯變慢或多用 token |
| 結束語音以回應 `finish` 觸發，並以 Windows 語音備援 | 官方未說明做法；論壇有 `gemini-4-live` 在工具回應後不出聲的回報 | 真實 API 實測 |
| 先 Console 後 WPF | 實測不過時不浪費介面的工 | 2026-12-22 使用者暫時無法實測、要求繼續開發，因此先做 WPF；M0 仍是驗收門檻 |
| C#／.NET 10 | 可重用 Deskmate 的執行器與 Live 連線程式 | — |
| 自訂座標工具，不用 `computer_use` | 官方支援清單沒有任何 Live 模型 | 清單加入 Live 模型 |
| MINIMAL thinking＋`BLOCKING` | LOW 以上只支援 `NON_BLOCKING`，難以保證一次一步 | 步驟判斷能力不足 |
| 程式複製進本專案，不跨 repo 參考 | 兩邊各自演進 | — |
| 程式先完成 M0～M2，實測延後 | 使用者 2026-12-22 無法設定金鑰，要求先完整開發 | — |
| Key 可用 DPAPI 儲存 | 使用者無法設定環境變數；不取用 WinAgent 已存的 Key | — |
| 點擊用真實滑鼠，不用 UIA Invoke | 點的位置就是模型看到的位置，自繪 UI 也適用 | 滑鼠點擊不穩定 |
| 實測記錄完整收發訊息 | 協定細節從未對真實伺服器驗證，失敗時需要原始訊息 | M0 通過 |
| 以「有沒有進展」為主要停止條件，步數只用來詢問是否繼續 | 模型逐步看畫面決定，事先無法知道需要幾步；固定 30 步約 6 分鐘就用完 | 實測常誤停或停得太晚 |
| 模型自己記進度（`progress`），不要求事先列完整計畫 | 免費層的影像 session 要靠壓縮與重連延長，舊對話會消失；完整計畫容易過時，且多用 token | 實測模型不填或填得太頻繁 |
| 小條滑鼠穿透，不做自動閃避 | 閃避需要移動視窗並重新比對，且仍可能擋到 | 穿透視窗會影響元素查詢 |
| WPF 確認用 F8／F9 | 對話框會搶走焦點，使展開的選單收起 | 與常用程式的快捷鍵衝突 |
| Console 版沿用對話框 | 現有流程待實測，不同時更動 | M1 通過 |

| 成功宣告要先核對一次畫面 | 2026-12-23 實測兩次沒完成或沒看畫面就回報完成；只靠提示詞不夠 | 核對後仍常誤報，或多花的回合太貴 |
| 確認分 `All` 與 `Important`，預設 `All` | 使用者 2026-12-23 要求減少詢問，付款、提交仍要人為確認。`Important` 靠字詞與按鍵判斷：沒有文字的圖示按鈕、字詞表沒列到的用語會直接執行 | 出現該問沒問的動作 |
| M0 未通過仍加入上兩項 | 使用者 2026-12-23 明確要求 | — |

### HUD 與語音（2026-12-23，使用者決定）

| 決定 | 理由 | 重新考慮的條件 |
|---|---|---|
| M0 未通過仍做 HUD、語音、錯誤說明、插話 | 使用者明確要求 | — |
| 單一常駐 HUD，取代主視窗與小條 | 使用者選擇 | 可取得焦點與不搶焦點的切換不穩定 |
| 按住說話，預設 `F7` | 不會收到其他聲音；使用者選擇 | 與常用程式衝突 |
| 語音直接送進任務 session，不接語音轉文字模型 | `gemini-4-live` 本來就收語音 | `probe voice` 無法穩定取得正確目標 |
| 目標由 `set_goal` 寫成文字並更新 `systemInstruction` | 聲音會被壓縮丟掉，新 session 也聽不到 | — |
| 插話以重建 session 處理 | 官方對生成中或工具等待中插入聲音的說明互相矛盾 | 實測可直接在同一 session 插話且更快 |
| 失敗時自動說明，另開 session | 原 session 可能斷線或有未回覆的呼叫 | token 花費過高 |
| 圖示只做一張，按鈕用系統字型圖示 | 向量字型縮放清楚 | — |
| 教學文件 `docs/guide.md` 在程式完成後撰寫 | 依實際程式碼寫，避免不一致 | — |

官方文件（2026-12-23）沒寫明、待 `probe voice` 確認：手動語音偵測下能否穩定呼叫 `set_goal`、`contextUpdate` 後是否記得目標、此模式是否接受 `clientContent`。

## 重用來源

`d:\SideProject\Deskmate\WinNet\src`（比 `WinAgent/` 新）：

| 檔案 | 用途 |
|---|---|
| `Deskmate.Core/Live/{WebSocketLiveTransport,Transport}.cs` | 連線；傳送佇列上限 256 KB 需依影格大小調整 |
| `Deskmate.Core/Live/{LiveProtocol,LiveSession}.cs` | 參考 setup、續接、goAway；不整檔搬 |
| `Deskmate.Windows/Automation/*` | 執行動作、擷取、Esc hook；新增座標點擊與 hit-test |
| `Deskmate.Windows/Platform/ScreenVision.cs` | 畫面變化偵測 |
| `Deskmate.Automation/Core/Agent/{AgentAction,SafetyPolicy}.cs` | 動作驗證與風險字詞 |

## 官方文件查到的限制（2026-12-22，經摘要工具讀取）

| 項目 | 數值 |
|---|---|
| 免費層 | TPM 65,000；RPM／RPD「Not set」；並行 session 數未載明 |
| 影像 | JPEG／PNG，最高 1 FPS；每張 70（low／medium）或 280（high）tokens，API 參考頁另寫 64／256 |
| session 長度 | 影音未壓縮 2 分鐘；開壓縮後不限 |
| 連線壽命 | 約 60 分鐘，約 57 分鐘送 `goAway` |
| 續接 handle | 最後一次連線結束後 2 小時內有效；工具執行或生成中不可續接 |
| 閒置 | 120 秒沒有 client 訊息以 1008 關閉 |
| 壓縮預設 | trigger 為 context 的 80%，target 為 trigger 的一半 |
| 計費 | 每回合重算整個 context |
| 回應 | 只能 AUDIO |
| 順序 | `realtimeInput` 與其他訊息之間不保證順序 |

來源：
[rate-limits](https://aistudio.google.com/docs/rate-limits)、
[模型頁](https://aistudio.google.com/docs/models/gemini-4-live.md)、
[session-management](https://aistudio.google.com/docs/live-api/session-management.md)、
[capabilities](https://aistudio.google.com/docs/live-api/capabilities.md)、
[Live API 參考](https://aistudio.google.com/api-reference/live)、
[media-resolution](https://aistudio.google.com/docs/media-resolution)、
[best-practices](https://aistudio.google.com/docs/live-api/best-practices.md)、
[computer-use](https://aistudio.google.com/docs/computer-use.md)

## 已知問題與風險

| 問題 | 影響 |
|---|---|
| 模型在桌面畫面的座標準確度沒有官方數據 | 可能不可行，M0 驗證 |
| TPM 是否重算歷史未載明 | 若重算，平均 context 12K 時約 5 回合／分鐘 |
| 壓縮與續接不增加 TPM | 長任務的速度受額度限制 |
| 影像最高 1 FPS | 快速變化或動畫會漏看 |
| 免費層內容用於改進 Google 產品 | 畫面上的資料會被送出，首次執行須告知 |
| Deskmate 曾在約 110～140 秒閒置時斷線 | 需心跳影格與續接 |
| 額度計算方式未知 | 預設以每回合完整 context 計算、上限 60,000／分鐘，可能過度等待 |
| BLOCKING 工具等待中能否送心跳影格未載明 | 長時間等待確認可能斷線，由續接處理 |
| UIA 名稱與模型描述語言不同時會要求確認 | 英文程式的確認次數較多 |
| 無法確認焦點是輸入欄位時會要求確認 | 小算盤、部分文件編輯區每次輸入都可能詢問 |
| Console 版在選單展開時跳出確認框，選單會因失去焦點而收起 | 該動作會被判定畫面已改變而不執行，可能重複詢問 |
| WPF 版以滑鼠點「同意」時，展開的選單仍可能收起 | 改用 F8 |
| 兩個以上的動作輪流重複且畫面有變化時，不會判定為沒有進展 | 到詢問步數時才停下 |
| 畫面有動畫或時鐘跳動時，會被當成有變化 | 由相同動作次數與詢問步數補足 |
| 遠端控制軟體或螢幕鍵盤送出的 F8／F9 可能被視為模擬按鍵而無效 | 改用滑鼠點按鈕 |

## 實測結果

| 日期 | 項目 | 結果 |
|---|---|---|
| 2026-12-22 | 單元測試（含本機 WebSocket 伺服器） | 通過 |
| 2026-12-22 | 電腦鎖定時可測的部分：測試視窗建立、確認框於停止時關閉、Esc 監看、Key 加密 | 通過 |
| 2026-12-22 | 電腦鎖定時可測的 M3 部分：視窗版面（深、淺色）、排除擷取的設定成功、確認的同意／拒絕／過早點擊／停止 | 通過（按鈕以程式觸發，未測實體滑鼠與按鍵） |
| 2026-12-23 | `selftest` | 通過；先修了自身兩個錯誤（腳本 JSON 少引號、跨執行緒讀取小條 handle） |
| 2026-12-23 | `probe connect`（一次） | 未通過：第一次辨識正確，收到工具結果後模型沒有再呼叫就結束回合 |
| 2026-12-23 | 視窗版：小算盤計算 `123*456` | 通過，2 步 |
| 2026-12-23 | 視窗版：蝦皮找最便宜的商品（使用者下的目標） | 只做了搜尋就回報完成 |
| 2026-12-23 | 視窗版：小算盤計算後轉十六進位 | 操作完成，但欄位顯示 0 時回報自己推算的 `1B3` |
| 2026-12-23 | 加入核對後，同一任務（Console、`--confirm important`） | 沒有詢問，畫面顯示 `1B3`，10 步，251,293 tokens。起點已在程式設計人員模式，沒有重現原本的情境 |
| 2026-12-23 | 視窗版同一任務（重要動作模式），小算盤停在上次的十六進位輸入 | 第一次：誠實回報「未完成」（3 步，74,271 tokens）。第二次：回報完成、答案 `29D` 與畫面一致但錯誤（應為 `1B3`，算式是以十六進位輸入），19 步，430,383 tokens，中途有兩段約 50～65 秒停頓（原因未查）；一次模型稱點「複製」、實際是退格鍵，未詢問 |
| 2026-12-23 | HUD：建置、107 項單元測試、`selftest` 26 項 | 通過；各狀態以算圖在黑、白背景檢查。中文輸入法與實體滑鼠拖曳未試 |
| — | 其餘 `probe`、M1～M3 其他桌面互動 | 未執行 |

`usageMetadata` 只附在回合結束的訊息。上述 251,293 的 prompt 為 244,564（cached 69,632），遠大於壓縮門檻 16,000，推測是整個回合各次生成的累加。約 35 秒用掉這些仍未出現額度錯誤，免費層 TPM 怎麼計算仍待 `probe tokens`。
