# vpp-cli

本机 VisionPro 的 Windows x64 CLI。通过模板和配方生成完整 VPP，支持保存态提取、SDK 重开、逐帧 Job 执行、证据索引和断言。首个验证环境是 VisionPro 9.26 SR1 和 .NET Framework 4.8。[设计](DESIGN.md)

## 编译与运行

在 PowerShell 中运行 `build.ps1`。使用固定的本机 .NET Framework x64 编译器。安装目录可通过 `-SdkRoot` 指定，运行时也可用 `VPP_SDK_ROOT` 指定。

预编译发布目录内可直接使用 `vpp.exe`。下列示例在源代码目录运行，使用发布目录时将 `$vp` 指向其中的可执行文件。

```powershell
.\build.ps1
$vp = (Resolve-Path .\bin\vpp.exe).Path
& $vp capabilities --json
& $vp capabilities --json --tool CogFitLineTool --probe
& $vp project-build project.json --out results/build
& $vp inspect results/build/project.vpp --sdk --out results/inspection
& $vp run-images results/build/project.vpp --images images.json --out results/run --frame-timeout 60
& $vp diagnose results/inspection --run results/run --out results/evidence
& $vp verify results/run --expect checks.json --out results/checks
```

每次选择新的空输出目录。按 VPP 摘要将结构、脚本、跑图记录和报告关联。支持目录内有空格的路径。CLI 的机器可读摘要写到标准输出和 `result.json`，进度写到标准错误。退出码 0 表示命令完成，2 表示请求、文件或规格有问题，3 表示 SDK 工作进程或运行失败，4 表示验收断言失败或运行记录未完成。已完成的批次中可能有工具错误，检查 `executionErrorFrames` 和每帧状态。

用 `python tests/run_smoke.py bin/vpp.exe .work/smoke-01` 复跑合成测试，所需图片由测试脚本生成。测试覆盖两种模板、原生绑定、PMAlign 训练、另进程重开、跳帧和恢复、CSV 及证据引用校验。

请在仓库外保存实际工程、训练图和运行证据。运行报告可能包含输入路径、图像和工程脚本。需分享可复现示例时，可从合成测试生成输入。

## 配方

`$root` 是根 ToolBlock，`$image` 是 Job 的原生 Image Source。其余节点按顺序声明。默认将工具放到根，`host` 可指向已声明的容器。工具 ID 使用能力目录列出的模板 ID；同名模板要求完整目录 ID。模板内设置可被 `set` 覆盖。再次保存在独立进程重开，实际保存值以 SDK 读回为准。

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

属性赋值接受标量、枚举名称和 `{"$type":"SDK 完整类型名","set":{...}}`。配方还可声明 `assets`，并在 `prepare` 中使用 `set`、`load-image`、`load-object`、`call`、`assert` 完成训练或模型准备。已列出节点的 Cognex 程序集自动加入脚本引用，其余本机 SDK 组件可在 `script.references` 中写明。工程内脚本负责循环、间接返回值和失效处理等业务逻辑。原生连线是否成功以保存重开后的执行证据为准。复杂动态成员也可由脚本取值后写入端子。

[配方规格](schemas/project.schema.json) · [图像清单规格](schemas/images.schema.json) · [断言清单规格](schemas/checks.schema.json) · [合成建工程示例](tests/make_fixtures.py)

从检测需求到新建 VPP 时，提供需求、样图和验收标准，请 Agent 用 `vpp-build` 写配方、构建、调参并验收。Agent 会交付 VPP、可重建配置和逐图证据。[构建 Skill](.agents/skills/vpp-build/SKILL.md)

## 取证与交接

- 无 `--sdk` 的 `inspect` 解码保存态数据。结构可读取程度见 `coverage` 和 `warnings`。SDK 重开使用受信工程，脚本可执行。完整跑图支持单 Job 文件采集，对明确启用外部 I/O 的文件返回错误。
- `run-images` 在同一个 Job 实例中按清单跑图。可选 `--observe` 接收 `{"schemaVersion":1,"tools":{"工具名或节点路径":["成员路径"]}}`，观察到的值写入工具的 `values.selected`。每帧输出 `trace.json`、`frame.json`、`acquired.png`、`records.json` 和 `graphics.json`。每次工具调用是一个事件。帧尾值可能来自较早的调用，核对 `executions` 和对应事件。CSV 通过 `--csv-outputs A,B` 从同一帧根端子快照读取。
- `diagnose` 支持静态取证，也可关联实跑。分析稿使用 `<!-- vpp-sha256: SHA256 -->` 标明工程版本，并用 `[EV-T0000]` 等 ID 引用证据，脚本可引用 `[EV-S0000#L12]`。用 `--notes notes.md` 校验证据后生成交接文档。业务解释一般还需结合需求和样图。
- `capabilities --evidence evidence.json` 可展示额外实测。证据按 SDK 产品与程序集版本和模板摘要绑定。`--probe` 加 `--tool` 在独立进程尝试实例化指定模板并返回实际类型与成员。
- 许可、采集驱动、第三方工具及特定硬件的运行覆盖依赖本地环境，按本次实际结果记录。

在本项目中，工程师可请 Agent 用 `vpp-handoff` 为指定 VPP 编写流程交接。Skill 以 VPP 副本、适用的需求和样图为输入，调用本机 CLI 取证和出稿。[交接 Skill](.agents/skills/vpp-handoff/SKILL.md)

## 生成 C# 调用骨架

首版支持在 Windows x64 上用 VisionPro SDK 执行受信 VPP 中的单个文件采集 Job。

### 确认端子契约

用 `inspect --sdk` 回读保存后的工程。由工程师确认上位机实际写入的输入、读取的输出，以及各自的用途、单位和缺测约定，再按[端子契约格式](schemas/scaffold-contract.schema.json)填写 `contract.json`。`inputSha256` 使用交付 VPP 的摘要，`host` 使用 `sdk-inspection.json` 中的完整 ToolBlock 路径。`key` 是 C# 读写使用的业务名称，`terminal` 和 `type` 对应 SDK 回读。检查跑图证据，确认选定端子或其有效性端子会在本帧更新。以下是距离输出示例。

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

生成目录包含 `VppCaller.cs`、固定工程和端子映射的 `InspectionContract.cs`、控制台示例，以及复用 CLI 离线执行逻辑的源码和构建脚本。骨架直接引用目标机安装的 SDK。使用 C# 集成时，在同一 STA 线程先执行一次 `VppSdk.Initialize()`，创建一个 `VppCaller`，对该实例逐图调用 `RunImage`，完成后释放实例。示例的第三个参数可传 JSON 对象文件，按 `inputs` 中的 `key` 每帧覆盖参数。省略输入时使用 VPP 保存值。VPP 另存或变更后，重新回读、确认契约和生成骨架。

调用类在指定 ToolBlock 的本帧 `Ran` 事件抓取输出。重复运行的块采用本帧最后一次快照。跳过的块报告 `not-run`，并按契约发布空值或报告缺失。允许为空的输出设置 `allowMissing: true`，可用 `validWhen` 指定同块的 Boolean 输出作为有效性端子。该端子须在本帧刷新，门控未通过时调用类发布空值。`allowMissing: false` 的输出在正常执行中缺失时报告契约错误。SDK 执行错误由运行状态和 `executionError` 表示，业务 NG 和“未评估”由约定的端子表达。

### 逐帧验收

用同一份锁定的 VPP 和有序图像清单分别运行 `run-images` 与 C# 示例。清单按正常、缺测、恢复排序。两次运行都沿用 VPP 保存参数，各自在一个 Job 实例上连续跑完。建议恢复帧使用测量值与首帧有差别的有效样图，便于察觉旧值沿用。

```powershell
& $vp run-images results/build/project.vpp --images images.json --out results/baseline --frame-timeout 60
& ./results/csharp/bin/VppSample.exe results/build/project.vpp images.json - 60
```

按帧对照 C# 的 JSON Lines 和 CLI 的 `frame.json`，核对 `imageSha256`、`acquiredSha256` 一致，且 `iterations` 为 1、`stopped` 为 `true`。按契约的 ToolBlock 和端子名定位该帧 `trace.json` 中对应块最后一次 `Ran` 的端子快照，逐项核对 C# 的 `outputs`、`sources` 与工程师确认的预期。

- **正常。** 读到本帧的业务状态和测量值，数值符合约定的单位与容差，取值来源为 `current`。
- **缺测。** 业务状态按契约表达“未评估”，允许缺失的测量值为 `null`。根据轨迹核对原因，跳过 ToolBlock 为 `not-run`，有效性条件未通过为 `invalid`，端子本帧实际输出空值为 `null`。局部缺测时也核对仍应有效的分项。
- **恢复。** 测量 ToolBlock 在本帧重新运行，取值来源恢复为 `current`，业务状态和数值与恢复帧的实际结果一致。

在逐帧记录中保留对应的源端子、实际值及预期，单列运行错误和证据缺口。
