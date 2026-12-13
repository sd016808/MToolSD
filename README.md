# MToolSD

Windows 遊戲翻譯工具：自動辨識引擎、擷取文本、用雲端或本地翻譯服務翻譯，並在遊戲執行時直接套用譯文；也能即時讀寫遊戲內的變數（記憶體修改）。

以 C# / .NET 9 + Avalonia 開發。

> 本專案與 MTool 作者沒有任何隸屬或授權關係。請只翻譯你擁有或已獲授權的遊戲內容。

## 支援的引擎

| 引擎 | 文本擷取 | 執行期套用譯文 | 記憶體修改 |
|---|---|---|---|
| RPG Maker MV / MZ | ✅ | ✅ 注入 `mtoolsd/agent.js`（不需偵錯埠，可移除還原） | ✅ `$game…` / `$data…` |
| Unity（Mono） | ✅ 資產、TextAsset、MonoBehaviour、程式字串 | ✅ BepInEx 5 + MToolSD 外掛，熱載入 | ✅ 單例、場景物件、靜態欄位 |
| Unity（IL2CPP） | ✅ 資產、global-metadata | ✅ BepInEx 6 + XUnity + TMP 外掛，可即時翻譯新文字 | ✅ |
| Ren'Py | ✅ rpa / rpyc / rpy | ✅ 執行期腳本，熱載入 | ✅ store 變數 |
| RPG Maker XP / VX / VX Ace | ✅ rgss 封包解密 | — | — |
| Unreal（pak v3–v12、locres） | ✅ 支援 AES 金鑰；Oodle 需自備 `oo2core` DLL | — | — |
| Artemis、Godot、Electron、Kirikiri、Wolf、RPG2000/2003、TyranoBuilder | ✅ | — | — |

沒有執行期套用的引擎，可以「匯出 JSON」（與 MTool 格式相容），再搭配對應工具寫回遊戲。

## 翻譯服務

Claude、OpenAI 相容 API、Google 翻譯、DeepL、本地模型（Ollama / LM Studio 等）。支援詞彙表、翻譯記憶、批次翻譯、鎖定條目。詳見 [docs/PROVIDERS.md](docs/PROVIDERS.md)。

## 使用

1. 「遊戲」頁選擇遊戲 exe 或資料夾 → 自動辨識引擎並擷取文本。
2. 「翻譯」頁批次翻譯、校對、鎖定。
3. 回到「遊戲」頁按「啟動遊戲」，譯文會直接套用；Unity IL2CPP 可勾「即時翻譯新文字」。
4. 「修改」頁可瀏覽、搜尋、修改遊戲變數，或整包 dump 成 JSON 編輯後套用。

專案與設定存在 `%APPDATA%\MToolSD`（`settings.json` 內含 API 金鑰，請勿分享）。

## 從原始碼建置

需要 .NET 9 SDK。

```powershell
dotnet build MToolSD.slnx
dotnet publish src/MToolSD.App -c Release -r win-x64 --self-contained false -o dist/MToolSD
Copy-Item resources dist/MToolSD -Recurse
```

### Unity 外掛（選用）

`resources/unity/` 已附編好的外掛 DLL。若要自己編：

- `plugins/UnityIl2Cpp`、`plugins/Bakin`：參考 `plugins/refs6/`（已附）。
- `plugins/UnityMono`：另外需要 `UnityEngine.dll`、`UnityEngine.CoreModule.dll`、`UnityEngine.TextRenderingModule.dll`。這些是 Unity 的專有檔案，本專案不散布，請從任一 Unity Mono 遊戲的 `*_Data/Managed/` 複製到 `plugins/refs/`。

### IL2CPP 中文字型（選用）

TextMeshPro 遊戲若缺中文字，XUnity 需要 TMP 字型資源包。請自行準備並放在 `resources/xunity/fonts/`（本專案不附字型）。

## 專案結構

```
src/MToolSD.Core   引擎偵測、擷取、翻譯、執行期注入、記憶體代理用戶端
src/MToolSD.App    Avalonia 介面
plugins/           遊戲內外掛（BepInEx 5 / 6、Bakin）
tools/MToolSD.Cli  開發用命令列（擷取測試、啟動測試）
resources/         執行期安裝到遊戲的 BepInEx、XUnity、外掛 DLL
docs/              格式與引擎說明
```

## 第三方元件

- [BepInEx](https://github.com/BepInEx/BepInEx)（LGPL-2.1）
- [XUnity.AutoTranslator](https://github.com/bbepis/XUnity.AutoTranslator)（MIT）
- [HarmonyX](https://github.com/BepInEx/HarmonyX)（MIT）、[Il2CppInterop](https://github.com/BepInEx/Il2CppInterop)（LGPL-3.0）
- [Avalonia](https://github.com/AvaloniaUI/Avalonia)（MIT）、[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)（MIT）

## 授權

MIT，見 [LICENSE](LICENSE)。
