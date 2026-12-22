# cua-preview-mcp

给 [cua-driver](https://github.com/trycua/cua) 加一个「正在操作的窗口」实时预览小窗：不抢焦点、置顶、可拖动缩放，并在预览里显示带点击波纹的虚拟指针。
做成 **MCP 透明代理** 后，任何 MCP 客户端（Lexora、Claude Code、Cursor……）只改一行连接配置即可使用，模型侧不需要任何额外调用。

A live, non-focus-stealing preview window for the window cua-driver is operating on — shipped as a transparent MCP stdio proxy around `cua-driver mcp`, plus a small WinForms preview helper driven by DWM thumbnails and a per-pixel-alpha pointer overlay.

> 仅 Windows。已在 Windows 11 + cua-driver 0.84.1 上实测。

---

## 它长什么样

```
MCP 客户端 (Lexora / 其它)
   │  原样转发 JSON-RPC —— 工具名与参数完全不变
   ▼
cua-preview-mcp.js  ──►  cua-driver mcp（子进程）
   │
   ├─ 结果里看到窗口（"Current view N · window 12345" / Windows:{"12345":…}）
   │     → 自动启动/复用 cua-preview.exe watch 12345
   └─ computer 调用带坐标动作（click / double_click / right_click / type / hover / drag / scroll 的 point）
         → 用当次截图 PNG 尺寸换算成 rx,ry → POST /pointer（click 触发波纹）
```

- 预览窗用 **DWM 缩略图**（`DwmRegisterThumbnail`）镜像目标窗口：目标窗口被遮挡或在后台被操作时照样实时更新；**不需要截屏循环，也不需要任何权限**。
- 指针画在一个跟随预览窗的**逐像素 alpha 分层窗口**（`UpdateLayeredWindow`）上，点击穿透、不抢焦点、不进任务栏。
- 指针造型是一个**圆角三角形的箭头头部**（只有箭头、没有柄；类似纸飞机头/飞书指针），尖端落在指针位置：青蓝渐变 + 白色圆角描边 + 柔光晕 + 阴影 + 高光；点击时为发光圆盘 + 双层扩散圆环 + 星点。
- 预览空闲（`--idle-ms`，默认 3 分钟）自动关闭；源窗口关闭时预览自动退出；代理退出时清理它启动的预览。

## 文件

| 文件 | 说明 |
|---|---|
| `cua-preview-mcp.js` | 透明 MCP 代理（Node，无第三方依赖） |
| `cua-preview.exe` | 预览小窗（已构建，可直接用） |
| `cua-preview.cs` | 预览小窗源码（WinForms + P/Invoke，无需 .NET SDK 即可用 PowerShell 编译） |
| `build.ps1` | 重新编译 `cua-preview.exe` |

## 要求

- Windows 10/11（x64）
- [Node.js](https://nodejs.org/) ≥ 16
- 已安装 cua-driver（`cua-driver doctor` 正常）
  ```powershell
  irm https://raw.githubusercontent.com/trycua/cua/main/libs/cua-driver/scripts/install.ps1 | iex
  cua-driver doctor
  ```
  缺省会在 `%LOCALAPPDATA%\Programs\Cua\cua-driver\bin\cua-driver.exe` 找它，也可用 `--driver` 指定，或确保 `cua-driver` 在 PATH 里。

## 快速开始

1. 克隆/下载本仓库到任意目录，例如 `D:\Code\cua-preview-mcp`。
2. 在 MCP 客户端里新增（或替换原来的 `cua-driver`）stdio 连接：

```json
{
  "mcpServers": {
    "cua-driver": {
      "command": "node",
      "args": ["D:\\Code\\cua-preview-mcp\\cua-preview-mcp.js"]
    }
  }
}
```

> 若原先已有指向 `cua-driver.exe mcp` 的连接，请删掉它，避免两套并存。
> 路径按你的实际位置修改；JSON 中反斜杠要写双份。

3. 在 **Lexora**：设置 → MCP → 导入 JSON → 测试连接 → 确认执行 → 启用。
4. 让 Agent 正常用 cua-driver 工具（`apps` / `computer` / …）操作某个窗口即可，预览与指针自动出现。

## 代理参数（追加到 args）

| 参数 | 默认 | 说明 |
|---|---|---|
| `--driver <path>` | `%LOCALAPPDATA%\Programs\Cua\cua-driver\bin\cua-driver.exe` | cua-driver 可执行文件 |
| `--preview-exe <path>` | 同目录 `cua-preview.exe` | 预览小窗可执行文件 |
| `--idle-ms <n>` | `180000` | 预览空闲自动关闭毫秒 |
| `--no-preview` | — | 仅透传，禁用预览 |
| `--log <file>` | 同目录 `cua-preview-mcp.log` | 代理日志 |
| `--edge <n>` | `360` | 预览长边像素（240–720）；实际尺寸不超过源窗口原生像素，不会把小窗放大得比源窗口还大 |

## 单独使用预览小窗

```
cua-preview.exe watch <hwnd> [longEdge=360] [x] [y] [--port 8790] [--idle 15000]
cua-preview.exe stop
```

- `hwnd`：窗口句柄（十进制，cua-driver `computer {}` 返回的 `Windows:{"461066":…}` 里的数字）。
- `longEdge`：预览长边 240–720，默认 360，按源窗口比例等比缩放。
- `x` `y`：初始左上角（省略=主屏工作区右上角）。
- `--port`：控制口起始端口（默认 8790，占用时顺延）。
- `--idle`：指针无更新自动隐藏毫秒（默认 15000）。

交互：拖动移动；右下角等比缩放；鼠标悬停显示标题与 ✕；源窗口关闭自动退出。

### 本地控制口（只绑定 127.0.0.1）

| 请求 | 说明 |
|---|---|
| `GET /status` | `{ok,hwnd,port,preview:[x,y,w,h],src:[x,y,w,h],pointer:[lx,ly]\|null}` |
| `POST /pointer` | 位置：`{"rx":0.6,"ry":0.5}`（相对源窗口 0–1）或 `{"x":..,"y":..,"space":"screen"\|"window"}`；加 `"click":true` 触发点击波纹；可带 `"idle_ms":N` |
| `POST /clear` | 隐藏指针 |

```bash
curl -s -X POST -d '{"rx":0.3,"ry":0.2}' http://127.0.0.1:8790/pointer
curl -s -X POST -d '{"rx":0.6,"ry":0.5,"click":true}' http://127.0.0.1:8790/pointer
```

## 重新构建

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

用系统自带的 PowerShell 5.1（Add-Type 调用 .NET Framework 编译器），不需要 .NET SDK。构建前请先结束所有 `cua-preview.exe` 进程（文件被占用会编译失败）。

## 故障排查

- **没有预览出现**：看 `cua-preview-mcp.log` 是否有 `spawn preview` / `preview <hwnd> port`；确认 `cua-preview.exe` 与 `cua-preview-mcp.js` 同目录；确认 `cua-preview.exe` 没被杀软拦截。
- **有预览没指针**：指针只对带坐标（`point`）的 `computer` 动作生效；按 `name`/`row` 的 UIA 点击没有坐标，不会移动指针。查看 `GET /status` 里的 `pointer` 与 `cua-preview.log`。
- **报 `failed to start ... cua-driver`**：cua-driver 没装或路径不对，用 `--driver` 指定，或确认 `cua-driver doctor` 通过。
- **点击动作没执行、提示 pixels changed**：这是 cua-driver 的视图过期保护（如记事本光标闪烁导致截图变化），重试该动作即可，与本代理无关。

## 已知限制

- 仅 Windows；只镜像同级桌面的顶层窗口（最小化窗口、弹出菜单、子窗口单独镜像效果有限）。
- 按名称/行号的 UIA 点击无坐标，预览只显示窗口不移动指针。
- 多个窗口的预览默认都会出现在右上角，可能重叠，可手动拖开。
- 仅对 `computer` 工具的 `point` 类动作自动送指针；其它工具的坐标语义不同，未处理。
- 每个预览一个进程；未做单会话窗口数上限。
- 预览尺寸：长边取 `--edge`（默认 360）与源窗口原生长边的较小值，按源窗口比例缩放，永远不超过源窗口原尺寸。

## 致谢 / 参考

- [trycua/cua](https://github.com/trycua/cua) — cua-driver（驱动、虚拟指针与后台操作）
- DeepSeek Harness 的 `@deepseek-ai/dsh-app-cast` — 浮动预览窗与「预览跟随 CUA 操作」的产品思路参考
