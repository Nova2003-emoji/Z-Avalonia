# 用其他 Agent 控制 ZCode 服务端

> 适用版本:CLI `0.17.3` / Server `3.19.0`(Linux x64)
> 本机 CLI 路径:`~/.zcode/server/bin/zcode`

---

## 方案 1:`zcode app-server` —— 官方控制协议(推荐)

CLI 自带 `app-server` 子命令,会在 **stdio** 上跑一个 JSON-RPC 协议("ZCode Protocol"),GUI/TUI 就是通过它控制服务器端的。任何外部 agent(其他编码助手、你自己的 Python/Node 脚本)把它当子进程拉起来,往 stdin 写 JSON-RPC 请求即可。

### 启动

```bash
~/.zcode/server/bin/zcode app-server
# JSON-RPC over stdio,可创建/恢复/续发消息到 zcode 会话
```

### 工作方式

- 通信格式:JSON-RPC,通过子进程的 stdin/stdout 收发
- 能力:创建会话、恢复会话(`sess_xxx`)、发送用户消息、接收流式回复、处理权限请求等
- 生命周期:由调用方(外部 agent)负责拉起和关闭子进程;每调用方可独享一个 app-server 实例

### Python 最小示例(jsonrpc 风格)

```python
import json, subprocess

proc = subprocess.Popen(
    ["~/.zcode/server/bin/zcode", "app-server"],
    stdin=subprocess.PIPE, stdout=subprocess.PIPE,
)

def send(msg):
    proc.stdin.write((json.dumps(msg) + "\n").encode())
    proc.stdin.flush()
    # 实际应持续读 stdout 并按 id/方法分发响应与通知
    return proc.stdout.readline()

# 1. 初始化握手 → 2. 创建/恢复会话 → 3. 发消息 → 4. 读流式响应
# 具体方法名以当前版本的协议为准(可用 --verbose 或抓包观察)
```

> 注意:协议由 GUI 客户端使用,方法名没有稳定文档承诺,版本升级时可能变动;建议第一次接入时先探测协议握手要求(method 名、参数结构)。

---

## 方案 2:Headless `--prompt` —— 最简单的脚本化方式

不跑常驻协议,每次调用跑一个 prompt,适合直接接进别的 agent 当"工具调用"用。

### 常用命令

```bash
# 单次执行,输出机器可读 JSON
~/.zcode/server/bin/zcode -p "总结这个目录" --json

# 恢复指定会话继续执行(会话持久化,可链式调用)
~/.zcode/server/bin/zcode --resume sess_xxx -p "继续刚才的任务"

# 恢复当前目录最近一次会话
~/.zcode/server/bin/zcode -c -p "接着上次的做"

# 附带本地文件
~/.zcode/server/bin/zcode -p "分析这段日志" --attach /path/to/log

# 指定权限模式(build / edit / plan / yolo / guarded)
~/.zcode/server/bin/zcode -p "修复这个 bug" --mode edit
```

### 关键参数速查

| 参数 | 作用 |
|---|---|
| `-p, --prompt <text>` | 无界面执行单个 prompt(`--prompt` 模式默认 `--mode yolo`) |
| `--json` | 输出机器可读 JSON |
| `--resume <sessionId>` | 按会话 ID 恢复持久化会话 |
| `-c, --continue` | 恢复当前目录最近会话 |
| `--attach <path>` | 附带本地文件,可重复多次 |
| `--cwd <path>` | 指定工作目录 |
| `--mode <mode>` | 权限模式:build / edit / plan / yolo / guarded |
| `--disallowed-tools <tools...>` | 本次运行禁用某些工具(如 `"Bash Edit"`) |
| `--target <text>` | headless 模式下设置会话目标 |

### 会话持久化

- 会话数据存放在 `~/.zcode/cli/db/`,配合 `--resume` / `-c` 可以做**有状态的多步编排**
- 典型用法:外部 agent 第一步用 `--json` 拿到 `sess_xxx`,后续每步 `--resume sess_xxx` 续发指令

---

## 两条路怎么选

| | 方案 1:app-server | 方案 2:headless |
|---|---|---|
| 集成成本 | 需实现 JSON-RPC 客户端 | 一条 shell 命令 |
| 实时性 | 流式、双向、可交互 | 单次调用、阻塞式 |
| 状态管理 | 连接内管理会话 | 靠 `--resume` / `-c` |
| 适合场景 | GUI 类客户端、深度编排 | 快速接入、把 zcode 当工具 |
