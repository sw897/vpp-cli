# vpp-cli

[简体中文](README.md) · [English](README.en.md)

面向 Cognex VisionPro 的 Windows x64 命令行工具与 Agent 工程底座。通过声明式 **VPP 工程配置（`project.json`）** 和本机工具模板生成可在 QuickBuild 中维护的 VPP，覆盖能力探测、保存态安全解码、独立进程 SDK 重开、逐帧 Job 离线执行、可校验交接取证、独立断言验收，以及供 C# 框架程序集成的配套 C# 调用骨架生成。

> **English summary:** A Windows x64 CLI and AI-agent harness for Cognex VisionPro (`.vpp` / QuickBuild). Build reproducible VPP jobs from declarative JSON configs, inspect saved states safely without executing embedded scripts, run offline image manifests frame-by-frame, generate citation-checked engineering handoff docs, verify outputs with JSON Pointer assertions, and scaffold C# host-application callers. See [README.en.md](README.en.md) for the full English guide.

- **首个验证环境**：Windows x64 · Cognex VisionPro 9.26 SR1 · .NET Framework 4.8（通过 `-SdkRoot` 或 `VPP_SDK_ROOT` 指向本机安装目录）
- **核心设计**：[设计方案（DESIGN.md）](DESIGN.md) · [项目约定（AGENTS.md）](AGENTS.md)
- **配套 Agent Skills**：[`vpp-build`（构建、交互定案与验收）](.agents/skills/vpp-build/SKILL.md) · [`vpp-handoff`（取证与流程交接）](.agents/skills/vpp-handoff/SKILL.md)

## 命令总览

所有业务命令均输出带 `schemaVersion` 的机器可读 JSON 到标准输出（同时落盘 `result.json`），进度写到标准错误，便于脚本与 AI Agent 直接编排；`vpp --help` / `vpp --version` 默认输出文本（`--version --json` 输出 JSON）：

| 命令 | 核心用途 |
| --- | --- |
| `vpp --version [--json]` | 查看当前 CLI 版本（纯文本或带 `cliVersion` 的 JSON） |
| `vpp capabilities --json [--tool ID] [--probe]` | 扫描本机 VisionPro `.vtt` 模板、SDK 类型元数据与 XML 说明，按需探测工具属性与可写性 |
| `vpp inspect FILE.vpp --out DIR [--sdk]` | 默认无 SDK 安全解码保存态（不执行内嵌脚本）；加 `--sdk` 在独立进程重开受信工程 |
| `vpp project-build SPEC.json --out DIR` | 按 VPP 工程配置（`project.json`）组装原生工具、输入/输出端口、原生连线、训练资产与脚本并保存 VPP |
| `vpp run-images FILE.vpp --images MANIFEST.json --out DIR` | 在单个 Job 实例中连续跑图，记录每帧采入图、工具调用轨迹、图形、状态，支持 `--observe` 与 `--csv-outputs` |
| `vpp diagnose INSPECT_DIR --out DIR [--run RUN_DIR] [--notes NOTES.md]` | 生成绑定 VPP SHA-256 的结构图与证据索引（`[EV-...]`），校验交接分析稿的证据引用并出稿 |
| `vpp scaffold-csharp INSPECT_DIR --contract CONTRACT.json --out DIR` | 按工程师确认的接口读写配置（`contract.json`）为 C# 框架程序生成可直接编译运行的 C# 调用骨架 |
| `vpp verify RUN_DIR --expect CHECKS.json --out DIR` | 用独立 JSON Pointer 清单断言分类、数值区间、执行次数及缺测恢复行为 |

## 编译与运行

### 环境要求

- Windows x64 与 `.NET Framework 4.8`（使用系统自带的 `Framework64\v4.0.30319\csc.exe`，无需额外安装 Visual Studio）
- 本机已合法安装 Cognex VisionPro SDK 及对应运行许可（默认读取 `%ProgramFiles%\Cognex\VisionPro\VisionPro`，可通过 `-SdkRoot` 或环境变量 `VPP_SDK_ROOT` 覆盖）
- Python 3（仅运行合成冒烟测试时需要）

### 编译与端到端示例

在 PowerShell 中运行 `build.ps1`。预编译发布目录内可直接使用 `vpp.exe`；下列示例在源代码目录运行，使用发布目录时将 `$vp` 指向其中的可执行文件：

```powershell
.\build.ps1
$vp = (Resolve-Path .\bin\vpp.exe).Path

& $vp capabilities --json
& $vp capabilities --json --tool CogFitLineTool --probe
& $vp project-build project.json --out results/build
& $vp inspect results/build/project.vpp --sdk --out results/inspection
& $vp run-images results/build/project.vpp --images images.json --out results/run --frame-timeout 60
& $vp diagnose results/inspection --run results/run --out results/evidence
& $vp scaffold-csharp results/inspection --contract contract.json --out results/csharp
& $vp verify results/run --expect checks.json --out results/checks
```

### 运行约定与退出码

- 每次命令须指定**新的空输出目录**，支持含空格的路径，并按 VPP SHA-256 摘要关联结构、脚本、跑图记录与报告。
- 已完成的批次中仍可能存在单帧工具错误，请检查 `executionErrorFrames` 和每帧状态；区分工程运行错误、验收断言失败与业务 NG（标为 NG 的图被正确判为 NG 属于验收通过）。

| 退出码 | 含义 |
| --- | --- |
| `0` | 命令执行完成 |
| `2` | 请求参数、输入文件、证据引用或规格校验失败 |
| `3` | SDK 工作进程或运行执行失败 |
| `4` | 验收断言失败或运行记录未完成 |

### 合成冒烟测试

```powershell
python tests/run_smoke.py bin/vpp.exe .work/smoke-01
```

所需图片与工程配置由测试脚本现场生成，不依赖任何客户数据。测试覆盖：类型模板与实例模板构建、原生连线、PMAlign 训练与保存重开、静态与 SDK 回读、跳帧缓存与恢复、CSV 导出、`diagnose` 证据引用校验、`verify` 断言以及 `scaffold-csharp` 生成编译与逐帧比对。

## VPP 工程配置

在 `project.json` 中写明工具、参数、输入/输出端口和连线，供 `project-build` 生成或重建 VPP（VisionPro 文档中对应 input terminal / output terminal）。在 CLI 二进制固定后，接入常规新厂家工具只需在工程配置中选用本机能力目录的模板 ID，无需改动 CLI 源码。

`$root` 是根 ToolBlock，`$image` 是 Job 的原生 Image Source。其余节点按顺序声明。默认将工具放到根，`host` 可指向已声明的容器。工具 ID 使用能力目录列出的模板 ID；同名模板要求完整目录 ID。模板内设置可被 `set` 覆盖，实际持久化结果以独立进程 SDK 读回为准。

```json
{
  "schemaVersion": 1,
  "host": { "job": "MeasureJob", "name": "Inspector" },
  "acquisition": { "manifest": "images.json" },
  "nodes": [
    {
      "id": "measure",
      "template": "CogDistancePointPointTool",
      "name": "Measure",
      "set": { "StartX": 10, "StartY": 10, "EndX": 16, "EndY": 18 }
    }
  ],
  "terminals": [{ "name": "Distance", "direction": "output", "type": "double" }],
  "links": [
    { "from": { "node": "$image", "member": "InputImage" },
      "to": { "node": "measure", "member": "InputImage" } },
    { "from": { "node": "measure", "member": "Distance" },
      "to": { "node": "$root", "direction": "output", "terminal": "Distance" } }
  ]
}
```

属性赋值接受标量、枚举名称和 `{"$type":"SDK 完整类型名","set":{...}}`。工程配置还可声明 `assets`，并在 `prepare` 中使用 `set`、`load-image`、`load-object`、`call`、`assert` 完成训练或模型准备。已列出节点的 Cognex 程序集自动加入脚本引用，其余本机 SDK 组件可在 `script.references` 中写明。工程内脚本负责循环、条件调度、间接返回值和失效处理等业务逻辑。原生连线是否生效以保存重开后的执行证据为准；复杂动态成员也可由脚本取值后写入相应端口。

- 规范与示例：[VPP 工程配置格式](schemas/project.schema.json) · [图像清单规格](schemas/images.schema.json) · [断言清单规格](schemas/checks.schema.json) · [合成建工程示例](tests/make_fixtures.py)

## 取证与交接

- **保存态安全解码与受信重开**：无 `--sdk` 的 `inspect` 直接解码 VPP 保存态，不执行内嵌脚本，可先核对结构覆盖率（`coverage`）、告警与脚本内容；确认受信后再加 `--sdk` 在独立工作进程重开。完整跑图支持单 Job 文件采集，对明确启用外部 I/O 的文件返回错误。
- **逐帧轨迹与缓存辨别**：`run-images` 在同一个 Job 实例中按清单连续跑图。可选 `--observe` 接收 `{"schemaVersion":1,"tools":{"工具名或节点路径":["成员路径"]}}`，观察值写入 `values.selected`。每帧输出 `trace.json`、`frame.json`、`acquired.png`、`records.json` 和 `graphics.json`。每次工具调用是一个独立事件；未执行节点的帧尾值可能来自较早调用，需结合 `executions` 与对应事件判断。`--csv-outputs A,B` 从同一帧根 ToolBlock 的输出端口快照写入 CSV。
- **可校验的交接文档**：`diagnose` 支持仅静态取证或关联实跑。分析稿首行用 `<!-- vpp-sha256: SHA256 -->` 声明工程版本，正文用 `[EV-T0000]`、`[EV-S0000#L12]`、`[EV-F0000-0001]` 引用证据；执行 `diagnose --notes notes.md` 时，CLI 会机械校验版本与每条证据引用是否真实存在后再生成最终交接文档。
- **能力探测与实测记录**：`capabilities --evidence evidence.json` 可叠加展示实测记录（按 SDK 产品/程序集版本与模板摘要绑定）；`--probe` 配合 `--tool` 在独立进程尝试实例化指定模板并返回真实类型与成员。许可、采集驱动、第三方工具及特定硬件的覆盖依赖本机环境，按本次实际结果记录。

## 生成 C# 调用骨架

首版支持在 Windows x64 上用 VisionPro SDK 执行受信 VPP 中的单个文件采集 Job。

### 确认接口读写配置

用 `inspect --sdk` 回读保存后的 VPP。由工程师确认 C# 框架程序要写入哪些输入端口、读取哪些输出端口，以及各项的用途、单位和缺测时的处理方式，写进接口读写配置（`contract.json`）。[接口读写配置格式](schemas/scaffold-contract.schema.json)

`inputSha256` 使用交付 VPP 的摘要，`host` 使用 `sdk-inspection.json` 中的完整 ToolBlock 路径。`key` 是 C# 用于读写的业务名称，`terminal` 和 `type` 对应 SDK 回读的端口名称和类型。用跑图证据核对输出端口在本帧的值及其有效性。以下是距离输出示例：

```json
{
  "schemaVersion": 1,
  "inputSha256": "<替换为实际 VPP 的 SHA-256>",
  "outputs": [
    {
      "key": "distance",
      "host": "Job[0]:MeasureJob/Inspector",
      "terminal": "Distance",
      "type": "System.Double",
      "unit": "px",
      "allowMissing": true
    }
  ]
}
```

### 生成与编译

```powershell
& $vp inspect results/build/project.vpp --sdk --out results/inspection
& $vp scaffold-csharp results/inspection --contract contract.json --out results/csharp
& ./results/csharp/build.ps1
```

生成目录包含 `VppCaller.cs`、记录 VPP 摘要和端口映射的 `InspectionContract.cs`、控制台示例，以及复用 CLI 离线执行逻辑的源码和构建脚本。骨架直接引用目标机安装的 SDK。使用 C# 集成时，在同一 STA 线程先执行一次 `VppSdk.Initialize()`，创建一个 `VppCaller`，对该实例逐图调用 `RunImage`，完成后释放实例。示例的第三个参数可传 JSON 对象文件，按 `inputs` 中的 `key` 每帧覆盖参数；省略输入时使用 VPP 保存值。VPP 另存或变更后，重新回读并确认接口读写配置，再重新生成骨架。

调用类在指定 ToolBlock 的本帧 `Ran` 事件抓取输出。重复运行的块采用本帧最后一次快照。跳过的块报告 `not-run`，并按接口读写配置返回空值或报告缺失。允许为空的输出设置 `allowMissing: true`，可用 `validWhen` 指定同一块中用于标记有效性的 Boolean 输出端口（须在本帧刷新；未通过时返回空值）。若 `allowMissing` 为 `false`，正常执行中缺少该输出会报告错误。SDK 执行错误由运行状态和 `executionError` 表示，业务 NG 和“未评估”由配置指定的输出端口报告。

### 逐帧验收

用同一份锁定的 VPP 和有序图像清单分别运行 `run-images` 与 C# 示例。清单按正常、缺测、恢复排序。两次运行均沿用 VPP 保存参数，各自在一个 Job 实例上连续跑完；建议恢复帧使用测量值与首帧有差别的有效样图，便于察觉旧值沿用。

```powershell
& $vp run-images results/build/project.vpp --images images.json --out results/baseline --frame-timeout 60
& ./results/csharp/bin/VppSample.exe results/build/project.vpp images.json - 60
```

按帧对照 C# 输出的 JSON Lines 与 CLI 的 `frame.json`，核对 `imageSha256`、`acquiredSha256` 一致，且 `iterations` 为 `1`、`stopped` 为 `true`。按读写配置中的 ToolBlock 路径和输出端口名，在该帧 `trace.json` 中找到对应块最后一次 `Ran` 的输出端口快照，逐项核对 C# 的 `outputs`、`sources` 与工程师确认的预期：

- **正常**：读到本帧的业务状态和测量值，符合约定单位与容差，取值来源为 `current`。
- **缺测**：业务状态按接口读写配置表达“未评估”，允许缺失的测量值为 `null`；按轨迹区分跳过 ToolBlock（`not-run`）、有效性未通过（`invalid`）或本帧实际为空（`null`），局部缺测时同步核对仍有效的分项。
- **恢复**：测量 ToolBlock 重新运行，取值来源恢复为 `current`，业务状态与数值与恢复帧一致。

在逐帧记录中保留源输出端口、实际值及预期，单列运行错误和证据缺口。

## Agent Skills 速览

仓库内置两套面向 AI Agent 的工程 Skill（位于 `.agents/skills/`），可直接随仓库加载使用：

| Skill | 适用场景 | 核心工作流 |
| --- | --- | --- |
| [`vpp-build`](.agents/skills/vpp-build/SKILL.md) | 从检测需求、样图和验收标准新建或改造可重建的 QuickBuild VPP | 支持**交互式构建**（小样实测对比测量方案分歧 → 工程师确认 → QuickBuild 现场改参回写 `project.json` 空目录重建 → 决策留档）与**独立盲测构建**；优先原生工具与原生连线、核对根输出使用方、执行维护演练，并可按需配套 `scaffold-csharp` |
| [`vpp-handoff`](.agents/skills/vpp-handoff/SKILL.md) | 接手历史 VPP、排障取证、编写《工程架构与算法流程》交接文档 | 副本保护 → 静态/SDK 取证 → 获准跑图与轨迹分析 → 撰写带 `[EV-...]` 引用的交接稿 → `diagnose --notes` 机械校验出稿，并可按需为既有 VPP 生成供 C# 框架程序集成的 C# 调用骨架 |

## 安全边界与免责声明

- **未知 VPP 执行风险**：`inspect --sdk`、`project-build`、`run-images` 以及生成的 C# 骨架均会加载并运行 VPP 内嵌 C# 脚本。面对未知或不可信来源的 `.vpp` 文件，务必先执行不带 `--sdk` 的静态 `inspect` 核查采集配置与脚本源码，确认安全后再启用 SDK 重开或离线跑图。
- **数据隔离**：请在仓库外保存实际客户工程、训练图、现场样图与运行证据。运行报告可能包含输入路径、图像和工程脚本；需分享可复现示例时，请使用 `tests/` 中的合成测试生成输入。
- **SDK 兼容性边界**：构建与离线执行部分逻辑使用了 `Cognex.VisionPro.Implementation.Internal` 内部命名空间（如文件采集与链路实现），目前仅在 **VisionPro 9.26 SR1** 实测验证；跨大版本使用前请先运行编译与冒烟测试确认兼容性。
- **非官方项目与商标声明**：本项目为独立开源工具（[Apache-2.0](LICENSE)），与 Cognex Corporation 无任何官方隶属、授权或背书关系。Cognex、VisionPro、QuickBuild 均为 Cognex Corporation 的注册商标或商标。本仓库**不包含也不分发**任何 Cognex 专有程序集、模板或运行许可，使用前需在目标机自行准备合法的 VisionPro 安装环境。
