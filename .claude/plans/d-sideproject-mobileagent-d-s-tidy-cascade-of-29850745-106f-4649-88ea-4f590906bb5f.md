# MobileAgent 改用 LiveAgent 模式，並移除 Gemma

## Context

使用者想知道 MobileAgent 改採 LiveAgent 的做法後效果是否較好，並移除效果差的 Gemma。

**目前的判斷**

| 比較對象 | 判斷 | 依據 |
|---|---|---|
| Gemma E4B | 很可能明顯較好 | E4B 上限 4096 tokens，提示詞已逼近；多目標任務失敗或假完成 |
| 現有的 Gemini Flash | 還不知道，要實測 | Flash 只有一次確認成功的紀錄；LiveAgent 的 M0 也尚未全部通過，曾回報錯誤答案 |

預期的改善主要來自「每步看圖、保留對話、核對名稱、完成前再核對」，不一定來自 Live 模型本身。所以實測分三組，分開看迴圈與模型的效果。

**已決定**：E4B、E2B 全部移除（不再有離線模式）；每步傳截圖，敏感處先塗黑。

**手機現況（唯讀檢查）**：S25 已連線且喚醒，裝著 debug 版 0.2.1，已存有 API Key。模型檔已不在手機上，但設定中仍有 E4B 字樣。MobileAgent 無障礙服務未啟用，目前啟用的是三星輔助選單。

## 做法

所有修改都在 `D:\SideProject\MobileAgent`；本 repo 未提交的變更不動。

### 1. 先測現有版本（A 組）
改程式前，用手機上的版本跑 Flash 基準，步驟見「驗證」。這組資料在覆蓋安裝後就難以重現。

### 2. 文件
更新 `docs/Architecture.md`、`docs/ActionProtocol.md`，新增 `docs/Features.md`（完成條件、不做的項目）與 `docs/Decisions.md`。**寫好後停下來請使用者確認，再寫程式**（全域守則要求）。

### 3. 移除 Gemma
- 刪除 `GemmaProvider`、`ModelDownload.kt`、`DownloadTest.kt`、`DeviceRegressionTest.kt`、所有 `app.local`，以及 `MainActivity`／`PanelActivity` 的下載、效能測試與模型選項。
- 移除 litertlm 相依、manifest 的下載服務、不再使用的權限與 native library，以及 `android-build.yml` 第 45 行的 litertlm 檢查（不刪 CI 會失敗）。
- 啟動時把 `E4B`、`E2B`、`未選擇` 改為 Gemini，刪除殘留的 `.litertlm`／`.part`，取消工作 201、202。
- 拿掉 `cloud` 參數，一律遮罩個資。現行以 `id == "Gemini"` 判斷，舊設定值會略過遮罩。

### 4. 重整迴圈（Flash 與 Live 共用）
主要檔案：`ControlService.kt`、`Screen.kt`、`Protocol.kt`、`Task.kt`、`Device.kt`。

- **單步函式**：從 `runAgent()` 拆出，回傳 `Outcome(message, ok, performed, stop?)`，由一處回覆模型。點擊或輸入失敗改為回報模型重選，不再結束任務。
- **模型介面**：一個 session 介面，負責開始、取得下一個動作、回覆結果與新畫面。Flash 以現有 `Request` 加歷史實作。
- **每步附圖與元素清單**：清單約 1500 字，可操作的優先；只有最新的 ID 有效。
- **塗黑**：`observe()` 記下敏感或含個資節點的外框，`recognize()` 改為回傳敏感文字行的外框，兩者塗黑後才編碼。OCR 失敗時該步只送遮罩後的文字。密碼欄位與封鎖 App 仍整頁停止。
- **鍵盤開啟時仍可截圖**，只禁止座標動作。目前 `capture()` 會拋錯，輸入文字後任務就會中斷。
- **過期判斷**：元素動作改為重新找到同一節點並比對名稱、viewId 與位置；座標動作比對目標附近的畫面（移植 `FrameDiff.Around`）。現行要求整頁一致、JPEG 位元組相同，動態網頁會一直被拒。
- **名稱核對**：`click` 增加 `target`，與節點名稱不符就不點，附新清單重選（移植 `SafetyPolicy.Matches`）。
- **完成核對**：`finish` 改為 `success, summary, evidence`；做過動作後宣告成功，先以最新畫面核對，每個任務最多 3 次。
- **保留**：`Safety`、三種模式、確認開關、`LoopGuard`、`RetryGuard`、不重複送出、`settle()`。

### 5. 新增 Live
新增 `Live.kt`，移植 `LiveProtocol`、`LiveClient`、`TokenMeter` 需要的部分：

- OkHttp WebSocket，使用獨立 client，不沿用 30 秒 `callTimeout`。
- 沿用 LiveAgent 的設定：`gemini-4-live`、`BLOCKING` 工具、目標放 `systemInstruction`、壓縮 16000／8000、session 續接。
- 影格放在 `functionResponses[].parts`（實測 20/20；先送影格再回覆為 0/20）。
- 斷線後附上已執行的動作與新畫面，結果不明的動作不重做。429 退避；等待額度與重連不計入任務逾時。
- 提示詞加入「載入中只用 `wait`」與 `progress` 進度紀錄。
- Live 模型名稱用新的設定鍵，不沿用 `alias`（目前是 `gemini-flash-latest`）。模型頁與浮球面板可切換 Flash／Live。

**不移植**：以座標為主的點擊、獨立的 `list_elements`（清單已隨每步附上）、Live 語音輸入與插話、模型語音。語音沿用現有的辨識與 TTS，收到的 Live 聲音直接丟棄。

## 驗證

**自動檢查**：`./gradlew testDebugUnitTest assembleDebug assembleDebugAndroidTest lintDebug`。新增測試涵蓋 setup JSON、訊息解析、每個呼叫只回覆一次、重連不重做、名稱核對、過期判斷、塗黑範圍、完成核對、舊設定轉換。

**實機比較**（以 `DebugReceiver` 啟動，看 logcat 並人工核對最終畫面）

| 組別 | 版本 |
|---|---|
| A | 現有版本＋Flash |
| B | 新迴圈＋Flash |
| C | 新迴圈＋Live |

| 任務，每組各 5 次 | 成功條件 |
|---|---|
| 開啟蝦皮首頁 | 網址列為 shopee.tw |
| YouTube 搜尋 speckit | 顯示搜尋結果 |
| 蝦皮搜尋 S26 並列出前三筆價格 | 回報的三筆與畫面一致 |

- 每次先把 Chrome 導到 `https://example.com`。B、C 交錯執行；A 先跑，受時段影響的可能性會在結果註明。
- 記錄成功、假完成、步數、耗時、tokens、429 次數。
- 若蝦皮有登入牆，第三項三組都改用同一個可公開瀏覽的購物網站。
- 另測：含電話或信箱的測試頁確實塗黑（只在 debug 版檢視）、鍵盤開啟時可繼續、任務中斷網後不重做。
- **判定**：成功次數較多且假完成沒有增加者設為預設；相同時選較快的。每項 5 次只能看出明顯差距。B、C 相近時保留 Flash，並提出是否移除 Live。

**手機上會做的變更**
- 啟用 MobileAgent 無障礙服務，保留三星輔助選單，測完還原原設定。
- 以同一 debug 簽章覆蓋安裝，保留 API Key。若簽章不符會先詢問，不直接解除安裝。
- 測試期間會操作 Chrome 與 YouTube，畫面會傳給 Google 並使用 API 額度。不登入、不購買、不傳訊息。

完成後更新 `CLAUDE.md`、`README.md`、`docs/`（含實測結果）。提交前先詢問。
