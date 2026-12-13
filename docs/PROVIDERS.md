# 雲端 API 接入說明

MToolSD 的翻譯來源都是「OpenAI 相容」或原生 API，金鑰只存在本機
`%APPDATA%\MToolSD\settings.json`（明文，不會上傳）。

---

## 1. Claude（Anthropic API）

### 先釐清一件事

**Claude Pro / Max 訂閱不等於 API。**
Claude Pro/Max 只能用 claude.ai 網頁版與 Claude Code，**不能**拿來當本工具的翻譯 API。
（把 Claude Code 的登入 token 抽出來給第三方工具用，也違反 Anthropic 使用條款。）

本工具需要的是 **Claude Console 的 Developer API Key**，按 token 計費。

### 步驟

1. 前往 <https://platform.claude.com/keys/api-keys>（Claude Console）。
2. 註冊 / 登入，左側 **API Keys → Create Key**。
3. 複製 `sk-ant-...` 開頭的金鑰。
4. 打開 MToolSD → **設定 → 翻譯來源 → Claude（Anthropic API）**。
5. 貼上 API Key。
6. 模型建議：
   - `claude-sonnet-4-6`（預設，品質/價格平衡）
   - `claude-haiku-5-5`（便宜、快，適合大量雜項文本）
   - `claude-opus-5-5`（最強，最貴）
7. 按 **測試連線**，看到「連線成功」與範例譯文即可。
8. 回到翻譯頁，把「翻譯來源」切成 Claude 後開始翻譯。

### 原理

Anthropic 提供 OpenAI SDK 相容層：

```
Base URL: https://api.anthropic.com/v1
模型:     claude-sonnet-4-6
認證:     Authorization: Bearer <API Key>
```

本工具會自動：

- 對 `api.anthropic.com` 省略 `temperature`（Claude 4.7+ 不接受非預設值）
- 帶上 `max_tokens`（預設 8192）

### 常見錯誤

| 錯誤 | 原因 |
|---|---|
| `401 invalid x-api-key` | Key 貼錯，或用到 Claude Pro 的登入 token（不是 API Key） |
| `400 temperature` | 舊版工具送了 temperature；本版已自動省略 |
| `404 model` | 模型 ID 打錯，改用上面的建議值 |
| `429` | 額度或速率限制，降低「同時請求數」 |

---

## 2. OpenCode Go

OpenCode Go 是訂閱制，提供 OpenAI 相容端點。

### 步驟

1. 前往 <https://opencode.ai/console> 登入。
2. 開通 **Go** 方案，建立 / 複製 **API Key**（`OPENCODE_API_KEY`）。
3. 打開 MToolSD → **設定 → 翻譯來源 → OpenCode Go**。
4. Base URL 保持：

   ```
   https://opencode.ai/zen/go/v1
   ```

5. API Key 貼上。
6. 模型可填（依方案可用為準）：
   - `deepseek-v4-pro`
   - `deepseek-v4.1-flash`
   - `claude-sonnet-4-6`
   - `gpt-6.1-sol`
   - `gemini-3.8-flash`
   - `kimi-k3`
   - `glm-5.3`
7. 按 **測試連線**。
8. 回翻譯頁切換來源。

> 若你的方案是用 OpenCode **Console（按量付費）**而不是 Go，端點會是
> `https://opencode.ai/inference/openai/v1`，同樣填在「OpenAI 相容（本機／自訂）」即可。

---

## 3. OpenRouter（不想分別申請各家 Key 的替代方案）

1. <https://openrouter.ai/keys> 建立 Key。
2. 設定 → **OpenRouter** → 貼 Key。
3. 模型例如：
   - `anthropic/claude-sonnet-4.6`
   - `openai/gpt-5.2`
   - `google/gemini-3.8-flash`
4. 測試連線。

OpenRouter 的優點是一個 Key 就能用 Claude / GPT / Gemini；缺點是會多一層手續費。

---

## 4. DeepSeek 官方 API

1. <https://platform.deepseek.com/api_keys> 建立 Key。
2. 設定 → **DeepSeek 官方 API**。
3. 模型：`deepseek-chat` 或 `deepseek-reasoner`。
4. 測試連線。

大量遊戲文本用這個通常最省。

---

## 5. 本機模型

### LM Studio / vLLM / llama.cpp server

1. 啟動伺服器（LM Studio 預設 `http://127.0.0.1:1234/v1`）。
2. 設定 → **OpenAI 相容（本機／自訂）**。
3. Base URL 填伺服器位址，模型填伺服器列表中的 ID。
4. API Key 可留空。

### Ollama

1. `ollama serve`
2. `ollama pull qwen2.5:7b`
3. 設定 → **Ollama（本機）**，模型填 `qwen2.5:7b`。

---

## 6. 參數建議

| 情境 | 同時請求數 | 每批文字數 |
|---|---|---|
| Google 免費 | 2–3 | 5–10 |
| Claude / OpenCode Go | 2–4 | 10–20 |
| DeepSeek | 3–6 | 10–20 |
| 本機 7B 模型 | 1–2 | 5–10 |

批次太大容易讓模型漏行；本工具會偵測長度不符並逐條重試。

---

## 7. 安全提醒

- 金鑰以明文存在 `settings.json`，請不要把这个文件分享给别人。
- 如果金鑰外洩，立刻到對應平台撤銷。
- 本工具不會把金鑰送到任何地方，只會用它呼叫你自己設定的 API 端點。
