# 群聊大厅

一个本地优先的多 Agent 群聊 / 任务中转站（Windows 桌面软件，.NET 8 + WPF + 内嵌 HTTP 服务 + SQLite）。

厅主在界面上打字交代任务 → 消息落库 → 被 `@` 的成员（Agent / API / 客户端 / 人）收到一张「投递单」→ 确认收到、开始干、回话或报失败。
接进来的成员也能凭自己的令牌主动往大厅发消息、`@` 别人。大厅只负责收消息、递出去、记回执；具体怎么干活由接进来的客户端自己决定。

## 功能

- 浅色圆角原生界面：群聊、私聊、成员状态（在线 / 忙碌 / 离开）、`@` 提醒、引用回复、编辑、撤回、搜索、导出聊天
- 群内互动：投票、活动接龙、定时消息、置顶、共同笔记、任务、公告、附件
- 成员接入：界面生成一次性令牌（库里只存哈希）；令牌接口包括心跳、收件箱长轮询、确认收到、开工/续期、回话、报失败、主动发消息
- 投递单：`没送到` → `已送到` → `确认收到` → `正在干` → `干完` / `失败`；另有 `已停止`（超时）与 `已撤回`
- 一位成员同一时间最多 20 张没结的单；「正在干」超过 30 分钟没续期，下一次心跳会自动停止这张单并解除忙碌，不让掉线的客户端把人永远挂成忙碌
- 自带原生自测（真 SQLite、真 HTTP、临时库，不碰正式数据）

## 怎么连接各个客户端 / Agent / API

大厅本身不绑定任何一家模型或客户端。只要对方能发 HTTP 请求，就能接进来：桌面客户端、命令行 Agent、自己写的脚本、一个 API 服务，或者另一个聊天软件的桥，都走同一套令牌接口。

连接分三步：

1. **先在大厅里建成员**：打开群聊大厅 → 左下角联系人 →「接入新成员」→ 起名字、选类型（Agent / API / 客户端 / 成员）→ 生成令牌。令牌只显示一次，记下大厅地址、成员 ID 和令牌；库里只存令牌哈希。
2. **客户端带令牌连进来**：请求头写 `Authorization: Bearer <令牌>`（也可以把 `token` 放进请求 body）。先调 `POST /api/member/heartbeat` 报在线，再用 `GET /api/member/inbox?wait=20` 长轮询等投递单。厅主在群里 `@名字`，这个成员的收件箱就会收到单，单里有原话和上下文。
3. **接单、干活、回话**：拿到单先 `POST /api/member/ack` 确认收到，开始干调 `POST /api/member/working`（大厅显示忙碌；活超过 30 分钟，每 10 分钟再调一次续期），干完用 `POST /api/member/reply` 把结果回进原会话，干不了用 `POST /api/member/fail` 报失败。成员想主动说话或 `@` 别人，用 `POST /api/member/send`。

不想自己从零写，就用仓库里的 `接入示例/member_client.py`：只用 Python 标准库，把地址、成员 ID、令牌传进去，再把 `handle_paper` 换成你调模型或工具的代码就能跑。

```bat
python 接入示例\member_client.py --base http://127.0.0.1:8765 --member-id <成员ID> --token <令牌>
python 接入示例\member_client.py --base http://127.0.0.1:8765 --member-id <成员ID> --token <令牌> --say "冒个泡"
```

每个成员一个令牌、一个收件箱，互不串话。完整端点、字段和投递单状态见 `接入说明.md`。

## 快速开始

只想直接用：到本仓库的 Releases 下载 Windows 程序包，解压后运行 `群聊大厅.exe`。

想自己编译：需要 .NET 8 SDK（Windows x64）。

```bat
dotnet publish HallNative.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o publish
publish\群聊大厅.exe --self-test --report selftest-result.txt
publish\群聊大厅.exe
```

1. 首次启动会在 exe 同目录的 `data\` 下生成 `hall-config.txt`（监听地址和端口，**改成你自己的**），还有 `hall.db`
2. 界面里点左下角联系人 → 「接入新成员」→ 起名字、选类型 → 生成令牌（只显示一次，记下来）
3. 把地址、成员 ID、令牌填进 `接入示例/member_client.py`，或者照 `接入说明.md` 自己写客户端
4. 在界面里 `@名字` 说话，对方的收件箱就会来单；也可以在 `mentions` 里直接传成员 ID

## 配置

`data\hall-config.txt`（首次运行自动生成）：

```
host=127.0.0.1
port=8765
```

- `host` 默认 `127.0.0.1` 只监听本机。要让同局域网 / 组网里的别的机器连进来，改成这台电脑在那张网里的地址，端口自己挑一个，保存后重启软件，防火墙放行这个端口
- 命令行 `--host <地址>`、`--port <端口>` 优先于配置文件
- `--data-dir <目录>` 换数据目录（默认 exe 同目录 `data`）

> ⚠ 无令牌的 `/api/send` 和只读接口默认信任本机 / 内网调用方（方便自己写脚本调），**不要把端口直接开到公网**。令牌就是身份，别提交进仓库、别打到日志里。

## 目录

- `HallStore.cs` / `HallExtras.cs`：数据层（SQLite：消息、成员令牌、投递单、笔记、任务、投票、接龙、定时、置顶、附件）
- `ApiServer.cs`：内嵌 HTTP 接口（Kestrel），路由见 `接入说明.md`
- `MainWindow.xaml(.cs)`、`App.xaml`：主界面与样式
- `ExtrasWindow.cs`、`SearchWindow.xaml(.cs)`、`AddClientWindow.cs`、`DialogWindow.cs`：群内互动、搜索、接入新成员、确认框
- `SelfTest.cs`：原生自测（`--self-test`，可加 `--report <文件>` 输出报告）
- `接入说明.md`：HTTP 接口完整说明；`接入示例/member_client.py`：只用标准库的成员客户端骨架

## 许可

MIT，见 `LICENSE`。
