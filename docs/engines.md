# MToolSD 引擎擷取經驗手冊

這份文件把「實際踩過的坑」固定下來。之後新增引擎或遇到新遊戲，先照這裡的流程判斷，不要重新猜。

## 1. 第一原則：文字在哪一層？

依序找，不要一開始就掃二進位：

1. **資料層**：引擎自己的腳本／資料庫（最容易、最完整）
   - RPG Maker：`data/*.json`
   - Artemis：`.pfs` 裡的 `.ast`（多語系區塊 ja/cn/tw/en）
   - Godot：`.pck` 裡的 `.tscn/.tres/.csv/.json`
   - Unity Dialogue System：執行期 `DialogueManager.masterDatabase`
   - Ren'Py：`game/*.rpy`
2. **序列化資產層**：Unity 的 `*.assets` / `resources.assets` / `sharedassets*`
3. **執行期顯示層**：TMP / UGUI / TextDrawer hook（只抓得到「顯示過」的字）
4. **通用二進位掃描**：最後手段，一定要加嚴格過濾
   - 先做「整檔文字可能性」檢查：控制字元比例 > 2% 或 UTF-8 替換字元 > 5% → 跳過
     （否則壓縮檔／msgpack／資料庫會產生「請鼡ゆ」「獩戠瑥敷湥」這種假日文）
   - 未知引擎在建立專案時會**自動**跑一次通用掃描，不必手動按

## 2. 編碼判定順序（亂碼的根源）

- **先驗 UTF-8**：用 `TextDecoder('utf-8')` 解，統計 `\uFFFD` 數量。
  - 0 個 → 幾乎確定是 UTF-8（現代遊戲腳本大多如此，Artemis 就是）
  - 少量（< 8）且假名數量不比 Shift-JIS 少 → 仍當 UTF-8
- **再試 Shift-JIS**（`TextDecoder('shift_jis')`）：舊日系引擎
- **中文遊戲**：`TextDecoder('gbk')`，且不要要求假名
- **不要整檔做 UTF-16 掃描**：ASCII 會被兩兩讀成漢字，產生
  `"is between"` → `獩戠瑥敷湥` 這種假日文。只有在確定是 C# `#US` 字串堆時才用。

### 已知亂碼特徵（看到就丟）

- 假名表碎片：`ヽヾーァィゥェォ…`、`々〆〇〈〡〰`
- UTF-16 誤讀：`獩戠瑥敷湥`、`猊浡汰彥`
- Shift-JIS 讀 UTF-8：`繝峨え縺`、`繝ｻ`、`窶ｧ`
- CJK 擴充 A/B 區（U+3400–4DBF、U+F900–FAFF）比例高 → 幾乎都是誤讀

## 3. 文字品質過濾（各引擎共用）

必要條件：

- 長度 2–800（Unity 資產建議 2–300）
- 含日文（假名或漢字）／中文（漢字）；技術字串一律排除
- 日文句子必須有**平假名**（`\u3041-\u3096`）；只有片假名或漢字的碎片多為誤讀
- 排除純識別字：`^[\w./\\-]+$`、`webassembly`、`function`、`undefined`、資源路徑
- 符號比例 > 40% 丟棄
- 含 `\uFFFD` 丟棄

## 4. 各引擎要點

| 引擎 | 文字位置 | 注意事項 |
|---|---|---|
| RPG Maker MV/MZ | `data/*.json` | 事件指令 401/102/405；外掛參數 356/357 要掃但需過濾識別字 |
| RPG Maker 2000/2003 | `.ldb` 等 | Shift-JIS 二進位掃描 |
| RGSS XP/VX/Ace | `Data/*.rxdata`（Ruby Marshal） | 需先解 Marshal |
| Wolf RPG | `Data.wolf` / `.dat` | UTF-8/Shift-JIS 近似掃描 |
| Ren'Py | `game/*.rpy` | 跳過 `translate`/`define` 行；執行期用 `config.say_menu_text_filter` |
| Kirikiri | `.xp3` → `.ks` | `.ks` 是 UTF-8；`[link text=...]` 也要抓 |
| Tyrano | `.ks` + DOM | 執行期用 CDP MutationObserver |
| Unity（Mono/IL2CPP） | `*_Data/*.assets`、`global-metadata.dat`、執行期 TMP | 靜態掃描是近似；**不要整檔做 UTF-16 掃描**（會把 ASCII 讀成漢字）；跳過 `globalgamemanagers`；Dialogue System 用 `masterDatabase` dump 最完整 |
| Godot 3/4 | `.pck`（v1/v2/v3）→ `.tscn/.tres/.scn/.res` | v3 的索引在 `u64 @32`；`.scn/.res` 是二進位，只做 UTF-8 + 嚴格過濾 |
| Artemis | `.pfs`（pf6/pf8）→ `.ast` | pf8 內容 XOR SHA1(index)；`.ast` 是 UTF-8，多語系區塊 `ja/cn/tw/en`，日文常是 `*テキスト*` 佔位 |
| Unreal | `.pak`（可能加密）/ `.utoc+.ucas`（UE5 IoStore） | 索引加密或 IoStore 就無法讀；MTool 也不支援 |
| AGTK / SRPG Studio | 自訂二進位／JS | MTool 用原生 Hook；MToolSD 先做通用掃描 |

## 5. 執行期 Hook（顯示層）

- Unity IL2CPP：BepInEx 6 + Harmony
  - `TMPro.TMP_Text.SetText / SetCharArray / set_text`
  - Dialogue System：`UITextField.set_text`、`StandardUISubtitlePanel.SetFormattedText`
  - 啟動時 dump `DialogueManager.masterDatabase` → `dialogue_db.jsonl`
- Unity Mono：BepInEx 5 + MToolSD.UnityPlugin.dll
- Bakin：`Yukar.Engine.TextDrawer.DrawString`
- Ren'Py：`config.say_menu_text_filter`
- Tyrano / NW.js：CDP 注入（MutationObserver + 字典）

## 6. 新引擎接入檢查清單

1. 先找特徵檔（`*.xp3`、`*.pfs`、`*.pck`、`_Data`、`Content/Paks`…），加到 `detect.ts`
2. 找「最大機會是文字」的容器：腳本／資料庫 > 序列化資產 > 顯示層
3. 寫解析器時先印 `entry 名稱 + 大小`，確認格式版本
4. 用「編碼判定順序」解碼，套用第 3 節過濾
5. 用真實遊戲驗證：
   - 條數合理（VN 通常數千到數萬）
   - 抽樣 10 條必須是通順句子
   - **亂碼 = 0**
6. 加入 `docs` 的表格與 `Home` 支援清單

## 7. 目前已知限制

- Unity 文字若在 **AssetBundle（UnityFS）** 內：
  - 未壓縮或標準 LZ4 的 bundle 可以試著解析，但許多商業遊戲會**加密或使用特殊壓縮**
  - 解析失敗時必須明確標示「AssetBundle 解析失敗，靜態擷取不完整」，不要給假條數
  - 例：`囮痴漢捜査官リナ` 的 197 條只是 UI／debug 字串；真正的劇情在 133MB 的 `intrialassets*.bundle`，目前解析不了 → 只能執行期 Hook
  - 例：`SO-45791` 的文字在 Unity Localization 的 bundle 內，同樣需要執行期 Hook
- Godot 的 `.scn` 是二進位，翻譯長度改變無法直接寫回；需要執行期替換
- Unreal 加密 pak / UE5 IoStore 不支援
- 靜態擷取永遠是「近似」；最終以執行期顯示層補齊
