# LiveAgent 教學

給第一次接觸本專案、熟悉 C# 但沒用過 Gemini Live API 的工程師。這裡只講概念與流程；數值、完成條件與決定理由請看 [architecture.md](architecture.md)、[features.md](features.md)、[decisions.md](decisions.md)。

## 1. 這套工具做什麼

使用者說或打一個目標，例如「在小算盤計算 123*456」。LiveAgent 把主螢幕的畫面傳給 `gemini-4-live`，模型每次回一個「工具呼叫」（點哪裡、打什麼字、開哪個程式），程式檢查過後代為執行，再把新畫面傳回去，直到模型呼叫 `finish`。

一個小算盤任務大致是：

1. `open_app("小算盤")`
2. `type_text("123*456", press_enter=true)`
3. `finish(success=true)`，程式要求模型對著最新畫面核對一次
4. 再次 `finish`，任務結束，回報 56,088

模型只決定「要做什麼」，能不能做、怎麼做由程式決定。

## 2. 分層與相依

```mermaid
flowchart TD
    App["LiveAgent.App<br/>WPF HUD 與光框"] --> Win["LiveAgent.Windows<br/>擷取、UIA、輸入、鍵盤 hook、麥克風"]
    Cli["LiveAgent.Cli<br/>run、probe、selftest"] --> Win
    Cli -. 只供 selftest .-> App
    App --> Core["LiveAgent.Core<br/>協定、任務迴圈、安全規則"]
    Win --> Core
    Tests["LiveAgent.Tests"] --> Core
```

`LiveAgent.Core` 不參考任何 Windows API，所以任務邏輯都能用假的螢幕與假的伺服器測試。

從這些檔案開始讀：

| 想了解 | 檔案 |
|---|---|
| 一個任務怎麼組起來 | [TaskRunner.cs](../src/LiveAgent.Windows/TaskRunner.cs) |
| 任務迴圈 | [AgentLoop.cs](../src/LiveAgent.Core/Agent/AgentLoop.cs) |
| 模型被告知什麼、有哪些工具 | [AgentPrompt.cs](../src/LiveAgent.Core/Agent/AgentPrompt.cs) |
| 連線、續接、重試 | [LiveClient.cs](../src/LiveAgent.Core/Live/LiveClient.cs) |
| 實際傳的 JSON | [LiveProtocol.cs](../src/LiveAgent.Core/Live/LiveProtocol.cs) |
| 安全判斷 | [SafetyPolicy.cs](../src/LiveAgent.Core/Agent/SafetyPolicy.cs) |
| 介面 | [HudWindow.xaml.cs](../src/LiveAgent.App/HudWindow.xaml.cs)、[TaskOverlay.cs](../src/LiveAgent.App/TaskOverlay.cs) |

抽換點是五個介面：`ILiveTransport`（WebSocket）、`IScreen`（擷取）、`IExecutor`（查元素與執行）、`ISpeaker`（聲音）、`IApprovalGate`（問使用者）。

## 3. 一步操作

```mermaid
sequenceDiagram
    participant M as gemini-4-live
    participant L as AgentLoop
    participant S as IScreen
    participant E as IExecutor
    participant U as 使用者

    L->>S: 擷取畫面
    L->>M: 畫面（JPEG）
    M->>L: toolCall，例如 click(x, y, target)
    L->>E: Resolve：這一點是什麼元素
    L->>L: SafetyPolicy 判斷
    alt 需要確認
        L->>U: 顯示動作與原因
        U->>L: F8 同意或 F9 拒絕
    end
    L->>S: 再擷取一次，目標附近有沒有變
    L->>E: 執行
    L->>S: 等畫面穩定
    L->>M: toolResponse（附新畫面）
```

幾個重點：

- 座標是 0～999 的相對值，[Frame.cs](../src/LiveAgent.Core/Agent/Frame.cs) 換算成實體像素。
- 模型「思考」時畫面可能已經改變，所以執行前會比對；差太多就不做，請模型重新判斷。
- 一次只做一個動作。同一回合的其他呼叫會回覆「沒有執行」。
- [ProgressWatch.cs](../src/LiveAgent.Core/Agent/ProgressWatch.cs) 偵測原地打轉（畫面沒變、重複同一動作）並停止。

## 4. 文字與語音如何開始

打字的目標直接寫進 `systemInstruction`。語音則分成兩個 session：第一個只負責聽，第二個和打字任務完全相同。

```mermaid
sequenceDiagram
    participant U as 使用者
    participant H as HUD
    participant A as 聽目標的 session
    participant B as 執行的 session

    alt 打字
        U->>H: 輸入目標
        H->>B: setup（目標在 systemInstruction）＋畫面
    else 按住 F7 說話
        U->>H: 按住、說話、放開
        H->>A: setup（手動語音偵測、set_goal 工具）
        H->>A: activityStart、audio、activityEnd
        A->>H: set_goal(goal)
        H->>U: 顯示聽到的目標
        H->>B: setup（目標在 systemInstruction）＋畫面
    end
```

為什麼要換 session：聲音進了對話歷史會被壓縮丟掉，而且實測（一次）發現手動語音偵測的 session 看不到工具回應前送的影格。把目標寫成文字再開新 session，後面的邏輯就只有一套。

相關程式：[TalkKey.cs](../src/LiveAgent.Core/Agent/TalkKey.cs)（按住與短按）、[Microphone.cs](../src/LiveAgent.Windows/Microphone.cs)、`AgentLoop.HandleGoalAsync`、`LiveClient.Restart`。

### 任務中插話

`Interjection` 是 UI 和任務迴圈之間的閘門。按下說話鍵就 `Begin`，迴圈在下一次要動電腦前停住；使用者送出（`Send`）就丟掉原 session、帶著新目標重開，取消（`Cancel`）就照原樣繼續。

```mermaid
sequenceDiagram
    participant U as 使用者
    participant I as Interjection
    participant L as AgentLoop
    participant M as session

    U->>I: 按下說話鍵（Begin）
    M->>L: toolCall
    L->>I: 有人要說話嗎？有，等待
    alt 送出
        U->>I: Send
        I->>L: 新指示
        L->>M: 丟掉原 session，開新的（附已做的事）
    else 取消
        U->>I: Cancel
        L->>L: 繼續原本的呼叫
    end
```

## 5. HUD 狀態

```mermaid
stateDiagram-v2
    [*] --> 待命
    待命 --> 收音: 按住 F7 或麥克風鈕
    收音 --> 待命: 短按或沒聽到聲音
    收音 --> 任務中: 放開
    待命 --> 任務中: Enter 或「開始」
    任務中 --> 確認: 敏感動作
    確認 --> 任務中: F8 同意
    確認 --> 結束: F9 拒絕
    任務中 --> 插話: 按住或短按 F7
    插話 --> 任務中: 送出或取消
    任務中 --> 結束: finish、沒有進展、Esc、錯誤
    結束 --> 待命
```

「任務中」的 HUD 不搶焦點、滑鼠穿透，而且用 `SetWindowDisplayAffinity` 排除在截圖外，模型看不到它也點不到它（[Overlay.cs](../src/LiveAgent.Windows/Overlay.cs)）。開始任務時先最小化，讓焦點回到使用者原本的視窗。

鍵盤 hook 會忽略程式模擬的按鍵：模型不能自己按 F8 同意，也不能替使用者「說話」。

## 6. 連線、續接與壓縮

- 免費層每分鐘有 token 上限，[TokenMeter.cs](../src/LiveAgent.Core/Live/TokenMeter.cs) 會在接近時先等待。
- 歷史太長時伺服器丟掉最舊的對話，但保留 `systemInstruction`，所以目標放在那裡。
- 已做過的事由程式自己記。偵測到壓縮或重新連線時，把摘要送給模型。
- `LiveClient` 用 `sessionResumption` 的 handle 續接；續接不了就開新 session，一樣送摘要。
- **結果不確定的動作不重做**：重連後若模型第一個動作和斷線前最後一個相同，會先擋一次。

## 7. 安全、失敗原因與日誌

```mermaid
flowchart TD
    A[工具呼叫] --> B{參數合格？}
    B -- 否 --> R1[回錯誤給模型]
    B -- 是 --> C{密碼欄位、管理員視窗、<br/>LiveAgent 自己？}
    C -- 是 --> R2[拒絕]
    C -- 否 --> D{試行模式？}
    D -- 是 --> R3[不執行，假裝成功]
    D -- 否 --> E{需要確認？}
    E -- 是 --> F{使用者同意？}
    F -- 否 --> R4[停止任務]
    F -- 是 --> G{畫面沒變？}
    E -- 否 --> G
    G -- 否 --> R5[不執行，請模型重看]
    G -- 是 --> H[執行]
```

預設是**試行模式**：只規劃，不操作電腦。畫面上的文字一律當資料，不當指令。

任務由程式判定失敗時，[FailureReport.cs](../src/LiveAgent.Core/Agent/FailureReport.cs) 另開一個沒有工具、不傳畫面的 session，把 [RunJournal.cs](../src/LiveAgent.Core/Agent/RunJournal.cs) 的紀錄交給模型解釋；連不上就顯示本機寫好的說明。

日誌在 `%APPDATA%\LiveAgent\`：

| 位置 | 看什麼 |
|---|---|
| `runs\*.jsonl` | 每一步的動作、是否執行、結果、元素名稱；結束狀態與原因；連線問題 |
| `probes\*.jsonl` | 實測時的完整收發訊息（影像、聲音只記長度） |

日誌不含輸入的文字、模型說的話與元素清單。除錯協定問題用 `probe`，因為一般任務不記錄訊息內容。

## 8. 動手練習

1. **跑測試**：`dotnet build`、`dotnet test`。看 [Fakes.cs](../tests/LiveAgent.Tests/Fakes.cs)，理解假伺服器怎麼一步步回工具呼叫。
2. **桌面自我檢查**：`LiveAgent.Cli selftest`。以腳本代替模型操作自建視窗，會短暫控制滑鼠鍵盤，電腦需解鎖，期間不要碰電腦。
3. **看一份紀錄**：先跑一次試行 `LiveAgent.Cli run "在小算盤計算 1+1"`，再打開最新的 `runs\*.jsonl`。
4. **新增一個工具**（例如拖曳）要改：
   - `AgentAction.cs`：動作型別與 `ActionParser`。
   - `AgentPrompt.cs`：工具宣告與使用時機。
   - `SafetyPolicy.cs`：需不需要確認。
   - `DesktopExecutor.cs`：實際執行。
   - 測試：`ActionTests.cs`、`LoopTests.cs`。
   - 文件：`architecture.md` 的工具表。

## 9. 名詞與常見問題

| 名詞 | 意思 |
|---|---|
| Live API | 透過 WebSocket 即時收發的 Gemini 介面 |
| session | 一段對話；可跨多條連線續接 |
| toolCall／toolResponse | 模型要求執行工具／程式回報結果 |
| frame | 送給模型的一張螢幕影像 |
| UIA | Windows 的 UI Automation，用來查某個位置是什麼元素 |
| setup | 連線後第一則訊息：模型、指示、工具、解析度 |
| manual activity detection | 由客戶端告訴伺服器語音從哪裡開始、哪裡結束 |

**模型為什麼只輸出聲音？** 這個模型只支援 `AUDIO` 回應；畫面上的文字來自 `outputAudioTranscription`。

**為什麼不用官方 SDK？** 直接用 `ClientWebSocket` 收發 JSON，協定行為看得清楚，實測時也能完整記錄。

**F7 沒有反應？** 有些遠端控制軟體送出的按鍵會被視為模擬按鍵。可改 `settings.json` 的 `TalkKey`，或用麥克風鈕。

**點錯位置？** 用 `probe accuracy` 比較模型選元素 ID 或座標時，測試視窗實際收到哪個按鈕的 Click 事件。`probe grounding` 另量座標是否落在目標外框內。任務日誌的「點擊元素 #」代表選了清單上的 ID；「未點擊」代表座標核對攔下動作。比較同一起始畫面的任務時，分開看 ReceiveMs、ActionMs、SettleMs 與 token 等待事件。
