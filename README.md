# OpenCIM.GEM.EquipmentSim / eapsim

GEM 设备模拟器：每次运行模拟一台 GEM 设备，维护一条 HSMS 连接和 E30 Communications / CONTROL 状态机，提供可编辑的状态变量（SV）、事件报告、预设场景和设备控制台 Web UI。

它与 EAP 业务解耦，只依赖 NuGet 上的 `OpenCIM.SECS.*` 基础包；EAP 的 CF、Router 等私有代码不在本仓库。

## 能力范围

- 设备实例配置：设备类型（`eap-sim-device-type`）与设备实例（`eap-sim-device`）两层，类型可 `extends` 继承；支持字段校验与覆盖。
- E30 状态机：Communications 7 个状态、CONTROL 5 个子状态，主机与设备发起的建链/上线流程。
- SV 存储：`ascii`、`binary`、`bool`、`uint1/2/4`、`int1/2/4`、`float4/8`；可选范围校验；内置状态变量只读，实时编辑。
- 内置消息：S1F1/2、S1F13/14、S1F15/16、S1F17/18、S2F17/18、S1F3/4、S6F11/12；并可按类型配置的自定义消息模板发送 SxFy。
- 场景与事件：载具到达/离开等 LoadPort 场景更新 SV，并按事件定义发送 S6F11 报告。
- 运行界面：本地 HTTP/JSON API、SSE 实时时间线、设备控制台 UI；CLI 与 MCP stdio 入口。
- V1 边界：`ProcessingState` 固定为 `IDLE` 只读，尚未模拟加工过程/配方；报警、Spooling、Limits、Trace、动态报告定义（S2F33/35/37）和 S7 配方接口尚未实现。

## 仓库内容

| 项目 | 说明 |
|---|---|
| `src/OpenCIM.GEM.EquipmentSim` | 配置、SV、E30 状态机、设备运行时、场景执行 |
| `src/OpenCIM.GEM.EquipmentSim.Cli` | `eapsim`：CLI、Kestrel 宿主、内嵌 UI、MCP |
| `tests/OpenCIM.GEM.EquipmentSim.Tests` | 配置/SV、状态机、真实 Connector 端到端、CLI/MCP/SSE/UI |
| `examples/loadport-gem.type.json` | LoadPort 设备类型，`extends` 内置 `generic-gem` |
| `examples/eqp001.device.json` | 单台 LoadPort 设备实例 |

测试内置 `TestHostPeer`（基于核心 Connector 的测试主机），不依赖旧单体仓库里的 `Eap.SecsSim`。

## 构建与测试

需要 .NET SDK 10.0.403（见 `global.json`）。首次使用加载工作区环境：

```bash
source /home/lwc/workspace/env/env.sh
```

默认 `NuGet.config` 只配置 nuget.org；本地联调、尚未发布 `OpenCIM.SECS.*` 时，先打包核心仓库到同级 `.local-feed`，再用 `NuGet.ci.config` 还原：

```bash
# 在 opencim-secs 仓库（与本仓库同级）
dotnet pack OpenCIM.SECS.slnx -c Release -o ../.local-feed

# 在 opencim-gem 仓库
dotnet restore OpenCIM.GEM.slnx --configfile NuGet.ci.config -p:NuGetAudit=false
dotnet build OpenCIM.GEM.slnx -c Release --no-restore -p:NuGetAudit=false -warnaserror
dotnet test OpenCIM.GEM.slnx -c Release --no-build --no-restore
```

`OpenCimSecsVersion` 默认 `0.1.0`，可用 `-p:OpenCimSecsVersion=<版本>` 覆盖。

## 快速开始

```bash
eapsim validate examples/eqp001.device.json
eapsim start --config examples/eqp001.device.json --instance demo
eapsim status --instance demo
eapsim ui --instance demo
```

`eapsim start` 会在后台拉起宿主，并输出实例名、HTTP 地址和带访问 token 的 `uiUrl`；浏览器打开 `uiUrl` 即可进入设备控制台。`serve` 在前台运行同一宿主。运行目录优先用 `EAPSIM_HOME`，否则为 `$XDG_RUNTIME_DIR/eapsim` 或 `/tmp/eapsim-<user>`；宿主只监听 `127.0.0.1`，API 需要 Bearer token。

连上 EAP 或其它 HSMS 主机后，可观察/操作：

```bash
eapsim operator online --instance demo    # 设备在 OFF-LINE 时发起 Attempt On-Line（S1F1）
eapsim operator remote --instance demo
eapsim sv get 3001 --instance demo
eapsim sv set 3001 FOUP-0002 --instance demo
eapsim scenario run lp1.carrierArrived --input carrierId=FOUP-0002 --instance demo
eapsim logs --instance demo --limit 50
eapsim stop --instance demo
```

## CLI

```text
eapsim start --config <设备实例配置> [--log <JSONL 路径>] [--instance <实例>] [--port <端口>]
eapsim serve --config <设备实例配置> [--log <JSONL 路径>] [--instance <实例>] [--port <端口>]
eapsim stop|shutdown [--instance <实例>]
eapsim status [--instance <实例>]
eapsim ui [--instance <实例>]
eapsim validate <设备实例配置>
eapsim operator <online|offline|local|remote> [--instance <实例>]
eapsim sv list|get <id>|set <id> <value>|reset <id> [--instance <实例>]
eapsim scenario list|run <id> [--input name=value ...] [--instance <实例>]
eapsim logs [--kind <session|state|rx|tx|sv|scenario|error>] [--limit N] [--offset N] [--instance <实例>]
eapsim mcp [--instance <实例>]
eapsim version | help
```

除 `mcp`/`help` 外，stdout 输出单个 JSON 对象：成功 `{"ok":true,"data":...}`，失败 `{"ok":false,"error":...}`；退出码 0 成功、2 用法/配置/SV 校验错误、3 未找到、4 状态冲突/宿主不可用、1 内部错误。

`eapsim mcp` 在 stdio 上提供 10 个 MCP 工具：`sim_start`、`sim_get_state`、`sim_operator`、`sim_list_svs`、`sim_get_sv`、`sim_set_sv`、`sim_reset_sv`、`sim_run_scenario`、`sim_read_log`、`sim_shutdown`。未运行宿主时，首次调用会按需拉起；诊断输出只写 stderr。

## 配置格式

- 设备类型（`format: "eap-sim-device-type"`）：`id`、可选 `extends`（`generic-gem` 或相对文件）、`identity`、`stateMachine`、`variables`、`events`、`messages`、`scenarios`、`stations`。
- 设备实例（`format: "eap-sim-device"`）：`eqpNo`、`type`、`connection`（`passive` 监听或 `active` 连接远端，含 `deviceId`）、可选 `overrides.variables`。
- 运行配置使用严格 JSON：未知字段报错，错误信息带 JSON 路径。

## Native AOT 发布

`OpenCIM.GEM.EquipmentSim.Cli` 启用 `PublishAot`，JSON、Kestrel 宿主和 UI 均为 AOT 安全实现：

```bash
dotnet publish src/OpenCIM.GEM.EquipmentSim.Cli/OpenCIM.GEM.EquipmentSim.Cli.csproj \
  -c Release -r linux-x64 -o artifacts/publish/linux-x64 -p:NuGetAudit=false
```

Linux 本机链接需要 `clang` 与 `zlib1g-dev`；Windows 需要 Visual Studio C++ 生成工具。发布后运行 `artifacts/publish/linux-x64/eapsim version`。

## CI/CD 与发布

- `.github/workflows/ci.yml`：push / PR / 手动触发。检出同一 owner 的 `opencim-secs`（PR 取目标仓库 owner），以 `0.0.0-ci` 打包核心库到 `.local-feed`，经 `NuGet.ci.config` 还原，在 Ubuntu/Windows 构建、测试、Native AOT 发布，运行 `eapsim version` 冒烟并上传 artifact。
- `.github/workflows/release.yml`：`vX.Y.Z` 标签触发。检出 `opencim-secs` 同名标签，以标签版本打包并覆盖依赖版本和 `eapsim` 自身版本，生成 `eapsim-linux-x64.tar.gz` / `eapsim-win-x64.zip` 并附加到 GitHub Release。
- 本仓库不发布 NuGet 包。发布列车：先给 `opencim-secs` 打标签并发布 NuGet，再给本仓库打同名标签。

## 许可

采用 **MIT + No Capture License (MITNC-1.1)**，这是 **source-available** 许可，不是 OSI 开源许可。完整条款见 [LICENSE](LICENSE)。分发二进制或源码时不得移除或改写许可条款与版权标识。
