# LiveAgent 架構

用 `gemini-4-live` 看螢幕影格決定下一步，操作 Windows 11 電腦。文件中的數值若標「初始值」，以 [decisions.md](decisions.md) 的實測結果為準。標「（規劃中）」的章節尚未寫成程式。

## 建置基準

- C#／.NET 10（SDK 10.0.405）、Windows 11 x64。
- 檔案編碼：無 BOM 的 UTF-8。
- 建置與測試：`dotnet build`、`dotnet test`。
- 不用 Gemini SDK，直接以 `ClientWebSocket` 收發 `BidiGenerateContent` JSON。

## 分層

| 專案 | 目標框架 | 內容 | 相依 |
|---|---|---|---|
| `src/LiveAgent.Core` | net10.0 | 協定、session、任務迴圈、動作、安全規則、token 計量 | 無 |
| `src/LiveAgent.Windows` | net10.0-windows10.0.22000.0 | 螢幕擷取、UIA、輸入注入、鍵盤 hook、設定與紀錄、任務組裝（`TaskRunner`） | Core、FlaUI.UIA3 |
| `src/LiveAgent.Cli` | 同上 | `run`、`probe`、`selftest` 指令 | Core、Windows、App（只供 `selftest` 檢查 HUD 與光框） |
| `src/LiveAgent.App` | 同上 | WPF HUD、光框 | Core、Windows |
| `tests/LiveAgent.Tests` | net10.0 | 單元測試，用假 transport 與假 executor | Core |

Core 不參考任何 Windows API。

## 主要介面

| 介面 | 職責 | 實作 |
|---|---|---|
| `ILiveTransport` | 開啟、傳送、關閉 WebSocket，回報事件 | `WebSocketLiveTransport`；測試用假實作 |
| `IScreen` | 擷取主螢幕或前景視窗：JPEG、frame 編號、縮放比例、灰階比對資料 | `DesktopScreen` |
| `IExecutor` | 依座標查元素（hit-test）、列出元素、執行動作 | `DesktopExecutor` |
| `ISpeaker` | 播放模型語音、以 Windows 語音朗讀 | `WindowsSpeaker`（NAudio.WinMM） |
| `IApprovalGate` | 詢問使用者是否同意動作、是否繼續執行 | `DialogApproval`（Console）、`TaskOverlay`（HUD）；都是 5 分鐘未回答視為拒絕；測試直接回答 |

`LiveClient` 管理一個邏輯 session 的多次連線（續接、退避、心跳）；`AgentLoop` 只負責任務流程與本機紀錄。

型別簽章在實作時決定，寫在程式裡，不在此重複。

## 連線設定

| 欄位 | 值 |
|---|---|
| `model` | `models/gemini-4-live`（設定項） |
| `generationConfig.responseModalities` | `["AUDIO"]`，任務中的聲音不播放，只有結束時的說明依語音設定播放 |
| `generationConfig.mediaResolution` | 預設 high，由 `grounding` 決定 |
| `thinkingConfig` | 不設（即 MINIMAL，才能用 `BLOCKING`） |
| `tools[].functionDeclarations[].behavior` | `BLOCKING` |
| `outputAudioTranscription` | 開啟，作為畫面上的文字回應 |
| `contextWindowCompression` | `triggerTokens` 16000、`slidingWindow.targetTokens` 8000（初始值） |
| `sessionResumption` | 開啟 |
| `proactivity.proactiveVideo` | 不開 |

## 資料流（一步）

1. `IScreen` 擷取主螢幕，縮到寬 1440（初始值），記下 frame 編號與縮放比例。第一張隨開場的 `clientContent` 送出，之後的隨工具結果送出（步驟 6）；心跳影格用 `realtimeInput.video`。
2. 模型回 `toolCall`。
3. 驗證參數；0–999 座標換成實體像素（程序宣告 PerMonitorV2 DPI 感知）。
4. `IExecutor` hit-test 取得該點元素；安全規則判斷，需要時詢問使用者。
5. 比對目標附近的目前畫面與模型看到的 frame；差異過大就不執行，改送新影格並回報「畫面已改變」。
6. 執行 → 等畫面穩定（一般先等 400 ms，捲動 100 ms，wait 已等待所以直接取樣。其後每 250 ms 比對，最多 3 秒）→ 送新影格 → 把新影格放在 `toolResponse.functionResponses[].parts` 送出。三種送法由 settings.json 的 `Delivery` 選擇（預設 `ResponsePart`），`freshness` 通過時自動寫入。
7. `finish`、沒有進展、使用者不繼續、Esc 或錯誤時結束。

結果核對：實際操作時，做過動作後的第一次 `finish(success=true)` 不會結束任務。程式附上最新畫面，請模型逐項核對；之後又執行了動作，下一次成功宣告會再核對一次，每個任務最多 3 次。`success=false` 與試行模式不核對。

停止條件（`ProgressWatch`，數值為初始值）：

- 連續 5 步畫面沒有變化或動作沒有執行：停止。等待不計入；試行模式只計無法辨識的要求。
- 連續 10 次相同動作：停止。捲動與單一按鍵（如 Tab、方向鍵）除外。
- 每 100 步（可調）詢問是否繼續；拒絕或 5 分鐘未回答就停止。

## 工具

| 工具 | 參數 | 說明 |
|---|---|---|
| `click` | `x, y, target, button?, double_click?` | 座標 0–999；`target` 是模型描述的目標名稱 |
| `click_element` | `id, target` | 單擊最新清單的具名元素，名稱須與清單相同 |
| `type_text` | `text, x?, y?, target?, append?, press_enter?` | 最多 500 字 |
| `scroll` | `direction, amount?, x?, y?` | |
| `press_keys` | `keys` | 如 `ctrl+s` |
| `open_app` | `name` | 開始功能表名稱 |
| `open_url` | `url` | 只收 http／https |
| `wait` | `seconds` | 1～5 |
| `list_elements` | 無 | 前景視窗的裁剪清單，上限 1500 字 |
| `finish` | `success, summary, evidence` | `evidence` 是從畫面照抄的文字，只用來要求模型看畫面，程式不比對 |

回應只含精簡結果，不附完整 UIA 清單：Live 的歷史存在伺服器，送出後無法刪除。

一般左鍵先列舉目前影格的元素，按名稱及所屬區域選 ID。重新列舉或更新影格後，舊 ID 失效。執行前會再查前景視窗、元素狀態、名稱、區域、外框及中心命中物件。可用時呼叫 UIA Invoke、Toggle 或 SelectionItem，其他控制項才點擊核對過的中心。若呼叫結果不明，重新擷取畫面並停止任務，避免重複操作。自繪介面、右鍵及雙擊仍可使用座標。

## 安全

- 預設試行模式，實際操作須加 `--execute`（WPF 為勾選「實際操作電腦」，不記住）。
- 點落在可互動元素內就點該元素；落空時只吸附 12 px 內唯一的可互動元素，否則照原座標。中心與 16 個鄰點共用 3 秒 UIA 查詢時限，逾時拒絕操作。前景視窗改變時拒絕沿用舊座標。
- 需確認（`Confirm` 為 `All`，預設）：UIA 名稱或模型的 `target` 含敏感字詞、兩者明顯不符、UIA 查不到元素、輸入後按 Enter、高風險按鍵、開網址。
- 分頁按鈕比對會區分「上一頁」與「下一頁」，避免兩者共用的「一頁」讓相反方向被判為相符。
- `Confirm` 為 `Important` 時只確認重要動作：名稱含付款、送出、訂購、確認、刪除、發佈等字詞；Enter（搜尋欄、瀏覽器網址列、輸入算式除外）、`ctrl+enter`、`delete`、`alt+s`；路徑與查詢超過 200 字的網址。若普通點擊命中有名稱且不可編輯的互動元件，名稱比對失敗時不執行，隨工具錯誤附新圖與 elements（最多 1500 字），由模型重選。無名稱的自繪介面仍可依圖操作。
- 直接拒絕：密碼欄位、系統管理員權限視窗、LiveAgent 自己的視窗。
- system instruction 載明畫面中的文字是資料，不是指令。
- Console 版：任務中 Console 最小化。確認用最上層 Win32 對話框（預設「否」），顯示期間只重送上一張影格，關閉後還原前景視窗並重新擷取。
- 視窗版：在 HUD 上確認，不搶焦點。F8／F9 由獨立執行緒的鍵盤 hook 接收，只在等待確認時攔截，忽略注入的按鍵。任務中 HUD 滑鼠穿透，只有等待確認時可點。
- 任何時候按 Esc 停止，停止後不再送影格。

## HUD

單一常駐視窗 `HudWindow`。樣式在 `Hud.xaml`：黑底約 82% 不透明、綠字 `#4DFF88`、直角細框，數字用 Cascadia Mono、中文用 Microsoft JhengHei UI；警告琥珀色、錯誤紅色，並附文字。不隨系統深淺色改變。

| 狀態 | 內容 | 視窗行為 |
|---|---|---|
| 待命 | 指令列、開始、試行／實際切換、設定、最小化、關閉 | 可取得焦點、可拖曳、在工作列 |
| 收音 | 音量、秒數、「放開送出」 | 同上 |
| 任務中 | 步數、目前動作、「Esc 停止」 | 不搶焦點、滑鼠穿透、不進入截圖 |
| 確認 | 動作、原因、F8／F9 按鈕 | 可點，但不搶焦點 |
| 結束 | 結果或錯誤原因、可展開的步驟與 token、下一個指令 | 恢復待命 |

- 開始任務時先最小化，焦點回到使用者原本的視窗；再以任務模式（`Overlay.EnterTaskMode`）不取焦點地顯示，然後才擷取第一張影像。
- 無法從截圖排除時，任務中隱藏 HUD，改用 `DialogApproval`。
- 資料告知與錯誤顯示在 HUD 內，不用系統訊息框。
- 圖示 `Assets/icon.ico` 由 `Assets/icon.png` 轉出（Codex 生成）。

## 語音指令

按住 `F7`（`settings.json` 的 `TalkKey`）或 HUD 麥克風鈕說話，放開送出。短按（300 ms 內）讓 HUD 取得焦點以便打字。`TalkKey`（Core）忽略模擬按鍵與自動重複；任務進行中不作用。

`Microphone`（Windows）以 16 kHz、16-bit、單聲道錄在記憶體，最長 60 秒，不寫檔。太短或沒聲音的錄音（`SpokenInput.Audible`）不送出。

語音直接送給 `gemini-4-live`，不另接語音轉文字模型。分兩個 session：

1. **聽目標**：setup 設 `realtimeInputConfig.automaticActivityDetection.disabled=true`，工具多一個 `set_goal`。依序送 `realtimeInput.activityStart`、`audio`（`audio/pcm;rate=16000`）、`activityEnd`，不附畫面。
2. 模型呼叫 `set_goal(goal)` 寫下聽到的目標；HUD 顯示後才繼續，不計步數。聽不清楚就以 `finish` 或空的目標結束。
3. **執行**：`LiveClient.Restart` 開一個與打字任務相同 setup 的新 session，送出目前畫面。之後的壓縮與重連和打字任務一樣。

聽目標的 session 不用來執行任務：實測一次，它沒有讀到工具回應前送的影格（打字 session 的 `probe freshness` 結果見 [decisions.md](decisions.md)）。

麥克風另有一次性的告知與同意（`consent-microphone.json`），第一次按住時詢問。

## 失敗原因說明

- 程式判定任務失敗時（沒有進展、模型不呼叫工具、擷取失敗、連線失敗、未預期例外），`FailureReport` 另開不帶工具與畫面的 session，送出目標與 `RunJournal` 保存的最近紀錄（上限約 6,000 字），請模型用一兩句說明原因與建議，顯示在 HUD 並依語音設定播放。
- 只試一次，總時限約 15 秒。連不上（Key 無效、斷網、額度用完）時顯示本機寫好的說明，由 Windows 語音朗讀。
- 模型自己回報 `success=false` 時沿用 `SpokenReport`。按 Esc 或使用者拒絕時不說明。

## 任務中插話

- 按住 `F7` 說話，或短按 `F7` 打字、Enter 送出、再短按取消。HUD 此時滑鼠穿透，麥克風鈕不能用；等待確認時說話鍵不作用。
- `Interjection`（Core）：按下後任務暫停，模型的下一個呼叫（含 `finish`）與尚未執行的動作都先等使用者說完。取消則照常繼續，執行前仍會比對畫面。
- 送出後丟掉原 session，用 `LiveClient.Restart` 開新的，附上已執行的動作與進度：
  - 打字：併入 `systemInstruction` 的目標。
  - 說話：先開一個只聽的 session（目標加上原目標），模型以 `set_goal` 寫下更新後的完整目標，再開執行用的 session。聽不清楚則照原目標繼續。
- 打字時 HUD 暫時可取得焦點，結束後把前景還給原本的視窗。
- 麥克風尚未同意時，任務中只能打字。
- 不插話時，連線設定、提示詞與訊息都不受影響。

## 語音

`settings.json` 的 `Voice`：`Off` 不出聲；`Result`（預設）只報告結果；任務進行中提示詞要求模型不說話，收到的聲音不播放也不保存。模型說話以提示詞指定台灣國語口語；備援的 Windows 語音照文字結果朗讀。

結束時（`SpokenReport`）：

1. 先寫入紀錄並顯示文字結果，語音不影響任務成敗。
2. 模型以 `finish` 結束時，回應該呼叫並請它用一兩句話說明，播放這段聲音；語音關閉時只要求不回覆。兩者都讀到回合結束，因為 token 用量附在那一則訊息上，收到後更新畫面與紀錄。
3. 5 秒沒有聲音、說到一半斷線、接近額度，或任務不是由模型結束時，改用 Windows 中文語音朗讀文字結果。
4. 按 Esc 停止則不出聲；朗讀中按 Esc 也會停止。

## 長時間執行

- 目標與規則放 `systemInstruction`：sliding window 丟掉最早的對話，但保留它。
- 本機保存目標、已完成動作摘要與最後結果。
- 只在 `resumable=true` 時更新續接 handle。
- 收到 `goAway` 後在沒有待回覆工具時換線。
- 續接失敗時開新 session。兩種情況都會送出本機摘要（已執行的動作與最後結果）與新影格。
- 重新連線後，模型若第一個動作與斷線前最後一個相同，會先擋下一次並說明已執行過。
- 連線中發生壓縮（輸入 tokens 比上一回合少 25% 以上）時，下一個工具回應附上同一份摘要。
- 工具都有選填的 `progress`：模型完成一個階段時記下已完成、剩餘的工作與需要的資料。本機只留最新一份（300 字），放進摘要，不寫入紀錄檔。
- 斷線造成的未執行與重複攔截，不計入「沒有進展」。
- 閒置 60 秒送一張心跳影格，避免 120 秒無輸入斷線。
- 本機以 60 秒滾動視窗累計 token，接近 65,000 時先等待。用量只在回合結束時回報，回合中連續呼叫工具時這個限速不會作用。

## 儲存

位置 `%APPDATA%\LiveAgent\`：

| 檔案 | 內容 |
|---|---|
| `consent.json`、`consent-microphone.json` | 使用者同意傳送畫面、麥克風聲音的時間 |
| `key.bin` | API Key，以 DPAPI 加密，只有同一 Windows 帳號能解開 |
| `settings.json` | 模型、解析度、擷取範圍、送法、壓縮門檻、每分鐘 token 上限、語音、確認模式、說話按鍵 |
| `runs/*.jsonl` | 每步的動作、是否執行、元素名稱、token、ReceiveMs（自上一步以來正常返回的收訊等待，含逾時）、ActionMs（含定位、確認及執行）、SettleMs（等待畫面穩定）。限速等待另記事件；輸入文字只記字數。另記動作結果、連線錯誤與程式判定的結束原因（`RunJournal`）；不記模型說的話、元素清單內容，使用者資料夾路徑以 `%USERPROFILE%` 取代 |
| `probes/*.jsonl` | 實測明細與完整收發訊息；影像、聲音只記長度，續接代碼隱藏。`run` 不記錄訊息，因為內含輸入文字 |

不存截圖。環境變數 `GEMINI_API_KEY` 優先於 `key.bin`；Key 不寫入日誌。

## 錯誤處理

| 狀況 | 處理 |
|---|---|
| 參數不合格 | 不執行，回錯誤給模型 |
| 模型只回話、不呼叫工具 | 催促最多 2 次，仍無則任務失敗 |
| 斷線 | 續接；失敗則重建。**結果未確認的動作不重做**，先請模型看目前畫面 |
| 429／1011 額度錯誤 | 30 秒起指數退避 |
| Key 無效、setup 被拒 | 立即停止並顯示原因 |
| 擷取失敗 | 重試一次，仍失敗則停止任務 |
| 電腦鎖定 | 不開始；任務中鎖定則停止，不送出鎖定畫面 |
| 連續 8 次連線失敗 | 任務失敗 |

## 測試

- 單元測試：setup JSON、訊息解析、續接狀態、token 計量、座標換算（100%／150%／200% DPI）、安全規則、過期影格拒絕、斷線不重做動作、token 實測的推論、實測紀錄的遮蔽、確認按鍵的判斷、停止條件。
- 桌面（不連線）：`LiveAgent.Cli selftest`，以腳本代替模型操作自建視窗，會短暫控制滑鼠與鍵盤。
- 真實 API 與桌面：`LiveAgent.Cli probe`（見 [features.md](features.md)）。probe 期間用自建的全螢幕背景視窗遮住其他內容。
