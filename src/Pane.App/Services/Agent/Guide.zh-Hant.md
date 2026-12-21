# pane：Pane 的 Agent 介面（api {{api}}）

pane 讓你讀取使用者在這臺 Windows 電腦上的剪貼簿歷史（含截圖）和備忘錄，並使用使用者放進 Pane 金鑰庫的 API Key。所有資料由正在執行的 Pane 提供；Pane 沒執行時 pane 會在背景啟動它，最多等 15 秒。

## 基本規則

- 輸出是單行 JSON：成功 `{"ok":true,"result":{…}}`，失敗 `{"ok":false,"error":{"code","message","hint"}}`。按 `error.code` 判斷，按 `error.hint` 決定下一步。不要解析標準錯誤，那裡只有給人看的等待提示。
- 例外：`pane secret get` 的標準輸出只有值本身；`pane secret run` 的輸出屬於子程式。這兩條命令的錯誤寫在標準錯誤，結束碼非 0。
- pane 從不提問。缺參數會直接報 `missing_argument`，補齊後重試即可。
- 結束碼：0 成功；2 用法錯誤；3 找不到；4 目前不允許；5 使用者未允許；6 連不上 Pane；7 儲存或網路錯誤；`secret run` 另有 125（pane 自己出錯）、126、127，其餘是子程式的結束碼。
- 不認識的欄位和 kind 值忽略即可。
- 先執行 `pane capabilities` 看哪些功能可用。`capability_disabled` 表示使用者還沒啟用 Agent 介面，請告訴使用者在 Pane 設定 →「能力」中啟用，不要反覆重試。

## 敏感內容與金鑰

- Pane 會辨識剪貼簿裡的 API Key、Token、私鑰、帶密碼的連線串等。這類條目帶 `"sensitive":true`，只給 `kind`（推斷的類型）、`hint`（如 `sk-p…ab12`）、複製時間、來源應用和視窗標題，**任何命令都不會給出明文**；搜尋也不會匹配它們的正文。
- 使用者讓你儲存剛複製的 key 時：用 `pane clip list --limit 10` 找到這條（看 kind、hint、來源和時間），然後 `pane secret add 名字 --from-clip <id>`，並根據對話填寫 `--service`、`--description`、`--endpoint`、`--tag`。值只在 Pane 內部流轉，你不會看到它。存入後這條預設從剪貼簿歷史刪除。一條裡有多個 key 時會報 `part_required`，按 `details.parts` 的 label 和 hint 選 `--part`。
- 名字要能當環境變數名，建議寫成 `OPENAI_API_KEY` 這種樣子。
- 使用金鑰首選 `pane secret run 名字 -- 程式 參數…`：金鑰作為同名環境變數注入子程式，子程式輸出裡出現的金鑰會被換成 `[secret:名字]`。要換變數名寫 `名字:變數名`（輸出裡仍換成 `[secret:名字]`）。可以一次寫多個。程式按 PATH 尋找，`.cmd`、`.bat` 經 cmd 執行；子程式繼承目前終端機的工作目錄、環境變數和標準輸入，結束碼就是子程式的結束碼。pane 自己出錯時結束碼是 125，錯誤寫在標準錯誤。
- 不想存、只用一次剪貼簿裡的 key：`pane secret run --from-clip <id> --as 變數名 -- 程式 …`，輸出裡換成 `[secret:變數名]`。這樣用不經使用者確認，key 不會存進金鑰庫，這條也不會從剪貼簿歷史刪除。一條裡有多個 key 時同樣用 `--part` 選擇；可以寫多組，按順序配對。遮罩擋不住子程式有意變形後的輸出；需要更嚴的控制時，請使用者把 key 存進金鑰庫並設為「用前確認」。
- `pane secret get 名字` 只在必須把值放進命令替換時用，例如 `curl -H "Authorization: Bearer $(pane secret get OPENAI_API_KEY)" …`。標準輸出只有值本身，不帶換行。不要直接執行它把值印出來，那會把金鑰留在對話裡。
- 遮罩不是安全邊界，只防止金鑰意外出現在輸出裡：它只換掉值原樣出現的地方（含網址編碼和目前代碼頁的形式），子程式把值變形後輸出（如倒序、Base64）是遮不住的；子程式輸出值的開頭後停頓超過 0.5 秒時，這一截會先原樣寫出，其餘部分仍會遮住。不要讓子程式以任何形式輸出金鑰。子程式的輸出經 pane 轉寫、不再直接連著終端機，彩色輸出可能消失。
- 某些金鑰設為「用前確認」時，`get`、`run`、`test`、`remove` 和 `add --replace` 會先等使用者在 Pane 中點允許：標準錯誤有一行等待提示，預設最多等 90 秒，可用 `--timeout 秒` 調整（5～600；`secret test` 固定等 90 秒，它的 `--timeout` 是請求逾時）。一次 `run` 用到的這類金鑰只確認一次。使用者拒絕報 `confirm_denied`，關掉確認視窗報 `confirm_canceled`，逾時報 `confirm_timeout`，結束碼都是 5。`confirm_denied` 不要重複請求，向使用者說明用途後由使用者決定。
- 想知道金鑰還能不能用：`pane secret test 名字`。Pane 向對應服務發一個唯讀請求（如 OpenAI 相容服務的 `/models`），不傳送任何使用者內容。`status` 為 `valid` 表示有效，為 `unknown` 表示服務傳回了其他狀態碼、無法判斷；服務拒絕報 `secret_rejected`（結束碼 1），連不上報 `network_error`，認不出服務又沒有 endpoint 時報 `test_unsupported`。網路請求預設 15 秒逾時，可用 `--timeout 秒` 調整。
- 從密碼管理器複製的內容通常不會進入剪貼簿歷史；這類 key 請使用者在 Pane 的金鑰庫裡手動新增。

## 剪貼簿

- 截圖複製後就是一條圖片條目。`pane clip read <id>` 讀圖片時返回一個臨時 PNG 的路徑（24 小時後刪除）；要長期保留用 `--out 路徑`。
- 歷史不限條數和時間，用 `--cursor` 翻頁即可讀完。

## 備忘錄

- 可讀取備忘錄清單、按關鍵字或 `#標籤` 搜尋（支援標題拼音）並讀取全文；`memo list` 按固定優先、修改時間由新到舊排列，支援 `--tag`、`--pinned` 與 `--cursor` 翻頁。
- 寫入僅支援新建（`pane memo add`，第一行為標題）與末尾追加（`pane memo append`，與原文之間自動空一行），不能改寫或刪除已有內容；正文可透過 `--text` 或管道 `--stdin` 傳入。開啟同步時寫入會隨備忘錄同步到其他裝置，結果中帶 `"sync":"on"` 或 `"off"`。若備忘錄視窗正開啟該條且有未儲存修改，`append` 會報 `memo_busy`。
- 正文中辨識出的 API Key、Token 等敏感片段在 `memo read` 和 `memo search` 中會被替換為 `[sensitive:編號 kind hint]`，且搜尋不會僅憑金鑰內容命中。需要存入金鑰庫時，執行 `pane secret add 名字 --from-memo <id> [--part N]` 按引用存入；備忘錄原文不會被修改。

## 命令一覽

{{commands}}

## 常見流程

1. 使用者說「把我剛複製的 DeepSeek key 存起來」：
   `pane clip list --limit 5` → 找到 `sensitive:true`、kind 為 `sk` 的最新一條 →
   `pane secret add DEEPSEEK_API_KEY --from-clip <id> --service DeepSeek --endpoint https://api.deepseek.com --tag ai`
2. 用它跑腳本：`pane secret run DEEPSEEK_API_KEY:OPENAI_API_KEY -- python app.py`
3. 使用者說「看看我剛才的截圖」：`pane clip list --type image --limit 1` → `pane clip read <id>` → 開啟返回的 path。
4. 使用者說「把這次會議結論記到備忘錄」：`pane memo add --stdin --tag 工作`（標題寫在第一行）。
