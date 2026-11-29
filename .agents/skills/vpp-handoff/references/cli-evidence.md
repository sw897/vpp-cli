# CLI 取证与引用

## 用同一份 VPP 关联证据

每次输出选新的空目录。已用 CLI 生成的读回和跑图目录，在摘要和工况一致时可用于本次交接。按项目许可决定受信 SDK 重开及板卡／文件脚本的离线执行范围。

```powershell
& $vp inspect $vpp --out $static
& $vp inspect $vpp --sdk --out $readback
& $vp run-images $vpp --images $manifest --out $run --frame-timeout 90 --timeout 300
& $vp diagnose $readback --run $run --out $index
& $vp diagnose $readback --run $run --notes $notes --out $publication
```

`images.json` 是有序清单，格式为 `{"schemaVersion":1,"images":[{"path":"sample.bmp"}]}`。相对路径按清单所在目录解析，可为每项填 `sha256`。实跑只适用于批准的离线条件。只有保存态时，用静态检查目录，并省略 `--run`。发生运行错误时，可以用原有检查目录交付静态解释，逐帧覆盖按实际证据写明。

## 找到需要的事实

| 材料 | 可回答的问题 |
|---|---|
| `inspection.json` 和 `sdk-inspection.json` | 保存的结构、SDK 重开后识别的工具路径、输入/输出端口定义、显式连线和脚本初始化状态。保存值标成保存态。 |
| `frame-NNN/trace.json` | 工具调用顺序、重复运行的每一次输入及结果、定位搜索区和坐标空间。按帧、工具路径和事件序号定位。 |
| `frame-NNN/frame.json` | 实际采图、Job 迭代、`rootStatus`、公开输出、各个工具的本帧 `executions`。 |
| `acquired.png`、`graphics.json` | 实际图像和原生图形。工具输出只有屏幕标签时，同时核对文字、颜色和位置。 |
| `evidence.json`、`structure.mmd` | 可引用的工具、输入/输出端口、连线、脚本、帧与事件。关系图中的虚线表示宿主层级，带证据编号的箭头来自显式连线。 |

需要深查一个字段时，可以用 `--observe` 提交 `{"schemaVersion":1,"tools":{"工具名或路径":["成员路径"]}}`。可从手册或 `capabilities --json --tool ID` 查证 SDK 成员。运行时选定值写入事件的 `snapshot.values.selected`。

一个工具节点可在一帧反复运行。以移动搜索区为例，按每次调用解释位置和匹配。最后一个工具值只代表最后一笔，`executions = 0` 的缓存值可能来自上一帧。CLI 数值输出和 UI 原生标签都可作为证据，引用时注明各自来源。脚本含计时或输出文件动作时，说明实际重定向路径及其影响。CSV 可按同帧的输出端口值和样图核对。

## 分析稿和出稿

第一行声明实际工程摘要。引用使用同一次 `diagnose` 索引里的 ID。流程图中的连线和分支应有绑定、脚本或运行证据。只有源码条件时，按脚本定义描述。

```markdown
<!-- vpp-sha256: 填写取证 JSON 里的 64 位 SHA-256 -->
# 工程名称

此段说明工程输入与测量来源。[EV-T0000]
这条分支在源码第 42 行定义。[EV-S0000#L42]
代表帧的测量和实际调用可回查。[EV-F0000] [EV-F0000-0001]
```

出稿目录包含 `handoff.md`、`diagnosis.md`、`evidence.json` 和 `structure.mmd`。为便于回查，保留检查、跑图、需求版本和分析稿。正文写出接手工程师可操作的参数位置与验证样图。用需求、保存态、当帧实跑或待核实来标明结论依据。对无独立真值的数值可以复算几何一致性，精度按实际证据报告。
