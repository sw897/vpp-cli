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
