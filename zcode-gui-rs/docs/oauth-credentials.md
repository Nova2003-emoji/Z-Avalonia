# OAuth 登录与凭据加密（0.4.13）

本文记录本仓库如何在不依赖官方闭源 desktop host 的情况下实现 ZCode 账号登录、
会话恢复与凭据加解密。目标是**与官方数据/协议保持字节级兼容**：官方 `zcode.cjs`
agent 仍读写同一份 `~/.zcode/v2/credentials.json`，并在需要时通过
`interaction/requestCredentialCipher` 让 host 代执加解密。

## 1. 合规与来源

- 依据：官方公开仓库 `zai-org/ZCode`（Apache-2.0），v4.0.0。
  - `packages/services/src/oauth/oauthService.ts`、`providers/*`
  - `packages/services/src/oauth/repo/oauthCredentialRepo.ts`
  - `packages/shared/src/oauth.ts`
  - `packages/shared/src/credential-security/systemCredentialCipher.ts`
  - `apps/zcode-cli/docs/design/v2/auth-login.md`
- 只使用**公开常量与公开协议**：OAuth provider id、token/authorize/业务登录端点、
  `zcode://oauth/callback` 深链、`enc:v2` 信封格式。没有复制官方源码文件；
  Rust 侧为按行为重写的独立实现。
- 未内置任何第三方账号、客户端密钥或 token；`client_id` 等公开标识由 OAuth
  初始化响应/官方常量提供，用户授权后 token 只落在本机凭据容器。
- 仓库内已有 `LICENSE`/`NOTICE` 说明 Apache-2.0 归属；对外分发时请同时保留
  上游仓库与许可证声明。

## 2. 登录流程

```
renderer                Rust host                        官方服务
   │ oauth.startOAuthWithPolling │                          │
   ├────────────────────────────►│ POST /oauth/cli/init     │
   │                             ├─────────────────────────►│
   │                             │◄── authorize_url, state, │
   │                             │    flow_id, poll_interval│
   │◄── {kind:"pending",url} ────┤                          │
   │ 系统浏览器打开 authorize_url │                          │
   │                             │ GET /oauth/cli/poll/{id} │
   │                             ├─────────────────────────►│
   │                             │◄── status=pending/ready  │
   │                             │    (poll_interval 下限 1s)│
   │                             │  ready → 换 token        │
   │                             ├─────────────────────────►│
   │                             │  Z.AI: POST 业务登录      │
   │                             ├─────────────────────────►│
   │                             │  写入 credentials.json   │
   │◄── {kind:"session",...} ────┤  广播 signed-in          │
```

- provider：`bigmodel`（order 0）、`zai`（1）、`zai_cn`（2）。
- 轮询使用初始化时生成的随机 32 字节 Bearer `poll_token`；`flow_id` 经 URL path
  segment 编码（`encodeURIComponent` 语义）。
- 超时：5 分钟（`OAUTH_TIMEOUT_MS`）。服务端返回 `poll_interval_sec`，下限 1s。
- 单飞：同一时间只保留一个 pending flow；新的 `startOAuth` 会清理旧的。
- 深链 `zcode://oauth/callback` 只做**归因**：若 flow 已完成则只记录/转发结果，
  不会再次换 token；重复或迟到回调安全。登录本身不要求注册 `zcode://` 处理器。
- Z.AI（`zai`/`zai_cn`）在持久化前调用 `https://api.z.ai/api/auth/z/login` 用
  OAuth access token 换取业务 token；BigModel 不交换。
- 会话恢复：读取 `oauth:<provider>:access_token`，解析 JWT `exp`（不校验签名，
  预留 30s），有效则先本地恢复再请求 `/oauth/profile`；过期走 refresh（BigModel）
  或提示重新登录。
- 退出：`logout(provider)` / `logoutAll()` 删除对应 key 并广播 `signed-out`；
  切换 provider 登录时清理其他 provider 的 key，避免串号。

### 环境变量覆盖（测试/私有部署）

| 变量 | 作用 |
| --- | --- |
| `ZCODE_GUI_OAUTH_API_BASE` / `ZCODE_API_BASE` | OAuth API 根（默认 `https://zcode.z.ai/api/v1`） |
| `ZCODE_GUI_OAUTH_APP_VERSION` | `X-ZCode-App-Version`（默认 `4.0.0`） |
| `BIGMODEL_OAUTH_TOKEN_URL` / `ZAI_OAUTH_TOKEN_URL` | token 交换端点 |
| `ZAI_OAUTH_AUTHORIZE_URL` | 授权页兜底端点 |
| `ZAI_BUSINESS_LOGIN_URL` | Z.AI 业务 token 交换端点 |
| `ZCODE_GUI_OAUTH_WEBSITE_ORIGIN` | 官网会话检查 origin（当前 `getWebsiteSession` 返回 null） |

单测使用本地 mock HTTP server 覆盖 init/poll/token/profile，不访问外网；
生产默认值不可被 renderer 覆盖。

## 3. 凭据容器

路径解析顺序（`CredentialStore::resolve`）：

1. `ZCODE_CREDENTIALS_FILE`（必须是绝对路径）
2. `ZCODE_DATA_BASE_DIR/.zcode/v2/credentials.json`
3. `<home>/.zcode/v2/credentials.json`

容器为 JSON object，key 形如 `oauth:zai:access_token`、`oauth:zai_cn:refresh_token`。
value 为明文（兼容旧数据）或信封：

```
enc:v2:<source>:<fingerprint>:<iv>.<tag>.<ciphertext>
```

- 各部分 base64url（无 padding）。
- `<source>`：`env`（文件密钥）或 `os`（系统密钥库）。
- `<fingerprint>`：密钥材料 sha256 的前 24 个 hex 字符；解密时校验，密钥变化会报
  `credential key source changed...`，不会静默产出垃圾。
- AES-256-GCM，12 字节随机 IV，16 字节 tag；AAD 为空（与官方一致）。

### 密钥来源

- `env`：
  - `ZCODE_CREDENTIAL_SECRET`（32–4096 字节），或
  - `ZCODE_CREDENTIAL_SECRET_FILE`，或
  - 同目录 `credential-secret`（32 随机字节 base64url，0600）。
  - 密钥 = sha256(secret)；空 secret/空文件视为不可用。
  - 首次加密时若容器没有绑定密钥，会生成 `credential-secret` 并写入
    `credential-source` = `env`。
- `os`（Windows）：凭据管理器 generic credential，target
  `{sha256(credentials.json 绝对路径)}.ZCode Credential Encryption`；
  blob 为 UTF-16LE（无 BOM）的 32 字节 base64 key；`CredReadW` + `CredFree`。
  写入后 `credential-source` = `os`。
- 旧格式 `enc:v1:`：按官方 legacy 派生尝试
  `sha256(secret)`、`sha256(trim(secret))`、`sha256(fallback)` 三个候选。
- 落盘：写临时文件（Unix `0600`，目录 `0700`）后 rename，避免半写文件。
- 进程内用 mutex 串行化 read-modify-write；官方 desktop 与 CLI 使用跨进程锁，
  因此运行本 shell 前应先退出官方桌面（与 README 的前置条件一致）。

## 4. agent 代执加解密

官方 CLI 发 `interaction/requestCredentialCipher`：

```json
{"requestId":"...","operation":"encrypt"|"decrypt","value":"..."}
```

host 应答 `{ok:true,value:"..."}` 或
`{ok:false,error:{code,message}}`；参数缺失/操作非法仍回 `-32602`。
`encrypt` 生成/复用密钥并返回完整信封，`decrypt` 校验 source/fingerprint 后返回明文。
这样 agent 不需要自己持有 AES 密钥，也不会把明文 token 写进日志/配置。

## 5. 验证

| 项 | 结果 |
| --- | --- |
| src-tauri `cargo test` | 112 passed / 2 ignored |
| backend harness `cargo test` | 113 passed / 2 ignored |
| `cargo clippy --all-targets -- -D warnings` | 通过（两 crate） |
| Windows `cargo xwin check --target x86_64-pc-windows-msvc` | 通过（schannel + CredReadW） |
| Windows `cargo xwin build --release` | 通过 |
| OAuth 单测 | 本地 mock server：init→poll pending→ready→token→profile；归因回调；JWT 过期 |
| 凭据单测 | env 往返/信封形状、未绑定自动发布 secret、明文与 `enc:v1` 兼容、删除 key |

尚未实机验证：Windows 上真实浏览器授权、凭据管理器 `os` 源读写、重启恢复；
Linux 未做真实账号登录。手工步骤见 `docs/windows-test-0.4.13.md` §4.13。

## 6. 已知边界

- `getWebsiteSession` 返回 `null`（未接入官网 cookie 会话）；不影响 OAuth 登录。
- 代码托管/企业 SSO 等官方私有 provider 未纳入；只实现公开的三个 provider。
- Coding Plan 额度/Off-Peak 取号仍需账号服务端能力，OAuth 登录只是前置条件。
- 不提供多账号并存；同一 provider 重新登录会覆盖旧 token。
