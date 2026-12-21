# pane：Pane 的 Agent 接口（api {{api}}）

pane 让你读取用户在这台 Windows 电脑上的剪贴板历史（含截图）和备忘录，并使用用户放进 Pane 密钥库的 API Key。所有数据由正在运行的 Pane 提供；Pane 没运行时 pane 会在后台启动它，最多等 15 秒。

## 基本规则

- 输出是单行 JSON：成功 `{"ok":true,"result":{…}}`，失败 `{"ok":false,"error":{"code","message","hint"}}`。按 `error.code` 判断，按 `error.hint` 决定下一步。不要解析标准错误，那里只有给人看的等待提示。
- 例外：`pane secret get` 的标准输出只有值本身；`pane secret run` 的输出属于子进程。这两条命令的错误写在标准错误，退出码非 0。
- pane 从不提问。缺参数会直接报 `missing_argument`，补齐后重试即可。
- 退出码：0 成功；2 用法错误；3 找不到；4 当前不允许；5 用户未允许；6 连不上 Pane；7 存储或网络错误；`secret run` 另有 125（pane 自己出错）、126、127，其余是子程序的退出码。
- 不认识的字段和 kind 值忽略即可。
- 先运行 `pane capabilities` 看哪些功能可用。`capability_disabled` 表示用户还没启用 Agent 接口，请告诉用户在 Pane 设置 →「能力」中启用，不要反复重试。

## 敏感内容与密钥

- Pane 会识别剪贴板里的 API Key、Token、私钥、带密码的连接串等。这类条目带 `"sensitive":true`，只给 `kind`（推断的类型）、`hint`（如 `sk-p…ab12`）、复制时间、来源应用和窗口标题，**任何命令都不会给出明文**；搜索也不会匹配它们的正文。
- 用户让你保存刚复制的 key 时：用 `pane clip list --limit 10` 找到这条（看 kind、hint、来源和时间），然后 `pane secret add 名字 --from-clip <id>`，并根据对话填写 `--service`、`--description`、`--endpoint`、`--tag`。值只在 Pane 内部流转，你不会看到它。存入后这条默认从剪贴板历史删除。一条里有多个 key 时会报 `part_required`，按 `details.parts` 的 label 和 hint 选 `--part`。
- 名字要能当环境变量名，建议写成 `OPENAI_API_KEY` 这种样子。
- 使用密钥首选 `pane secret run 名字 -- 程序 参数…`：密钥作为同名环境变量注入子程序，子程序输出里出现的密钥会被换成 `[secret:名字]`。要换变量名写 `名字:变量名`（输出里仍换成 `[secret:名字]`）。可以一次写多个。程序按 PATH 查找，`.cmd`、`.bat` 经 cmd 运行；子程序继承当前终端的工作目录、环境变量和标准输入，退出码就是子程序的退出码。pane 自己出错时退出码是 125，错误写在标准错误。
- 不想存、只用一次剪贴板里的 key：`pane secret run --from-clip <id> --as 变量名 -- 程序 …`，输出里换成 `[secret:变量名]`。这样用不经用户确认，key 不会存进密钥库，这条也不会从剪贴板历史删除。一条里有多个 key 时同样用 `--part` 选择；可以写多组，按顺序配对。遮罩挡不住子程序有意变形后的输出；需要更严的控制时，请用户把 key 存进密钥库并设为「用前确认」。
- `pane secret get 名字` 只在必须把值放进命令替换时用，例如 `curl -H "Authorization: Bearer $(pane secret get OPENAI_API_KEY)" …`。标准输出只有值本身，不带换行。不要直接运行它把值打印出来，那会把密钥留在对话里。
- 遮罩不是安全边界，只防止密钥意外出现在输出里：它只换掉值原样出现的地方（含网址编码和当前代码页的形式），子程序把值变形后输出（如倒序、Base64）是遮不住的；子程序输出值的开头后停顿超过 0.5 秒时，这一截会先原样写出，其余部分仍会遮住。不要让子程序以任何形式输出密钥。子程序的输出经 pane 转写、不再直接连着终端，彩色输出可能消失。
- 某些密钥设为「用前确认」时，`get`、`run`、`test`、`remove` 和 `add --replace` 会先等用户在 Pane 中点允许：标准错误有一行等待提示，默认最多等 90 秒，可用 `--timeout 秒` 调整（5～600；`secret test` 固定等 90 秒，它的 `--timeout` 是请求超时）。一次 `run` 用到的这类密钥只确认一次。用户拒绝报 `confirm_denied`，关掉确认窗口报 `confirm_canceled`，超时报 `confirm_timeout`，退出码都是 5。`confirm_denied` 不要重复请求，向用户说明用途后由用户决定。
- 想知道密钥还能不能用：`pane secret test 名字`。Pane 向对应服务发一个只读请求（如 OpenAI 兼容服务的 `/models`），不发送任何用户内容。`status` 为 `valid` 表示有效，为 `unknown` 表示服务返回了其他状态码、无法判断；服务拒绝报 `secret_rejected`（退出码 1），连不上报 `network_error`，认不出服务又没有 endpoint 时报 `test_unsupported`。网络请求默认 15 秒超时，可用 `--timeout 秒` 调整。
- 从密码管理器复制的内容通常不会进入剪贴板历史；这类 key 请用户在 Pane 的密钥库里手动添加。

## 剪贴板

- 截图复制后就是一条图片条目。`pane clip read <id>` 读图片时返回一个临时 PNG 的路径（24 小时后删除）；要长期保留用 `--out 路径`。
- 历史不限条数和时间，用 `--cursor` 翻页即可读完。

## 备忘录

- 可读取备忘录列表、按关键词或 `#标签` 搜索（支持标题拼音）并读取全文；`memo list` 按固定优先、修改时间从新到旧排列，支持 `--tag`、`--pinned` 与 `--cursor` 翻页。
- 写入仅支持新建（`pane memo add`，第一行为标题）与末尾追加（`pane memo append`，与原文之间自动空一行），不能改写或删除已有内容；正文可通过 `--text` 或管道 `--stdin` 传入。开着同步时写入会随备忘录同步到其他设备，结果中带 `"sync":"on"` 或 `"off"`。若备忘录窗口正打开该条且有未保存修改，`append` 会报 `memo_busy`。
- 正文中识别出的 API Key、Token 等敏感片段在 `memo read` 和 `memo search` 中会被替换为 `[sensitive:编号 kind hint]`，且搜索不会仅凭密钥内容命中。需要存入密钥库时，运行 `pane secret add 名字 --from-memo <id> [--part N]` 按引用存入；备忘录原文不会被修改。

## 命令一览

{{commands}}

## 常见流程

1. 用户说「把我刚复制的 DeepSeek key 存起来」：
   `pane clip list --limit 5` → 找到 `sensitive:true`、kind 为 `sk` 的最新一条 →
   `pane secret add DEEPSEEK_API_KEY --from-clip <id> --service DeepSeek --endpoint https://api.deepseek.com --tag ai`
2. 用它跑脚本：`pane secret run DEEPSEEK_API_KEY:OPENAI_API_KEY -- python app.py`
3. 用户说「看看我刚才的截图」：`pane clip list --type image --limit 1` → `pane clip read <id>` → 打开返回的 path。
4. 用户说「把这次会议结论记到备忘录」：`pane memo add --stdin --tag 工作`（标题写在第一行）。
