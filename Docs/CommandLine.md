# Git Bash 命令行

从 GitHub Releases 下载任一 Windows x64 ZIP 并解压。`SemiconductorCsvAnalyzer.Cli.exe` 与桌面 EXE 位于同一文件夹。「数据分析」和「数据管理」快捷方式用于桌面应用。`SKILL.md`、`cli-workflows.md` 和 `ini-layout.md` 在解压后的程序根目录。若客户端按文件夹安装 Agent Skill，可把这三个文件一起复制到名为 `csv-analyzer` 的文件夹，并在客户端指定 CLI 路径。自带运行时包的 CLI 解压即可使用。依赖框架包的 CLI 需 .NET 8 Runtime x64，Desktop Runtime 已包含它。 [V2.1.27 Release](https://github.com/ttt3t/semiconductor-data-analyzer/releases/tag/V2.1.27) · [.NET 8 下载](https://dotnet.microsoft.com/download/dotnet/8.0)

CLI 和桌面版均支持Excel 工作簿（.xls、.xlsx、.xlsm、.xlsb）及模板（.xlt、.xltx、.xltm）。用 `inspect --file` 查看可用工作表，用 `--sheet` 选择目标表。CSV 仍使用原有解析器。

在 Windows 的 Git Bash 中运行 `SemiconductorCsvAnalyzer.Cli.exe`。用引号包住含空格或中文的路径，文件参数可写成 `D:/测试数据/首测.stdf`。本页示例适用于 V2.1.27 CLI，可通过 `--help` 查看命令。

```bash
CLI='/c/Tools/SemiconductorCsvAnalyzer.Cli.exe'
"$CLI" --help
```

## 本机读取模式

CLI 启动时会读取当前用户在桌面端保存的模式、目录和工作预算。未设置时沿用原有模式。可以在数据管理左下角或分析器“设置 → 数据缓存设置”中选择 SSD 缓存。现有命令与参数保持不变，每个 CLI 进程独立管理数值块。导入或计算后，已保存的缓存合计超过 2 GB 时按写入时间从旧到新清理。Test Item 主列表的统计结果仅在内存中保存。即使命中缓存也需要能读取原始文件。缓存包含真实测试数据，按本机权限管理，勿将其作为登记源或随产品配置分发。

## 找到产品和测试步骤

```bash
"$CLI" products
```

默认使用同一 Windows 用户的数据管理目录。返回产品及其测试步骤的名称和 ID。产品或步骤名称重名时使用 ID。也可创建一个产品，加载从桌面端导出的产品 INI 时会带入原有 Testflow。

```bash
"$CLI" create-product --name '产品 A' --ini 'D:/配置/产品 A.ini'
```

普通解析 INI 会建立一个常温测试步骤。此时可用 `--kind FT` 指定 FT。测试或自动化需要单独的产品目录时，相关命令均可传入 `--catalog 'D:/自动化/catalog.json'`。

## 登记原始文件并查看良率

同一步骤内的复测优先按测试时间判断。产品 INI 的 [ManagedProduct] 中，Settings 的 RetestByChipCount 默认为 false。设为 true 后，缺少测试时间时优先将去重芯片数较多的文件作为首测。

```bash
"$CLI" register --product '产品 A' --step '常温' \
  --lot L01 --wafer W01 \
  --file 'D:/测试数据/常温 首测.stdf' --file 'D:/测试数据/常温 复测.stdf'

"$CLI" files --product '产品 A'
"$CLI" yield --product '产品 A'
"$CLI" yield --product '产品 A' --recalculate
```

- 使用多个 `--file` 时，文件按输入顺序登记到同一个测试步骤。STDF 默认读取文件内的批次、晶圆和测试时间。CSV 与 Excel 用 `--lot` 指定批次。管理统计优先读取文件中的片号，包括 CSV / Excel 的 `WaferColumn` 和 STDF 的 WIR / WRR。文件名提取的登记片号只在缺失时使用。`register --wafer` 与 `edit-registration --wafer` 表示手动指定单片。多片文件应省略该参数。`yield --recalculate` 会重读原始文件，并刷新按片统计。CSV 和 Excel 沿用产品解析 INI，单次登记可用 `--ini` 指定布局。
- `register` 成功时写入产品目录和新统计。重复登记返回原 ID，`added` 为 `false`。本批选中的文件有解析失败时整批退出，保留上次目录。产品中其他已登记文件的失败数量可在 `failedFiles` 查看。
- 已运行的数据管理窗口可点击左侧「刷新目录」查看更新。
- `yield` 返回已保存的良率，`current` 表示结果与当前配置和源文件状态是否一致。使用 `--recalculate` 按当前源文件重新计算并保存。有文件读取失败时 `current=false`。如果 `usingPreviousResult=true`，`yields` 和 `calculatedUtc` 来自上次完整计算，`fileStatuses` 说明最近一次失败。处理失败文件后重新计算，确认 `current=true` 且 `failedFiles=0`。

用 `inspect --file` 查看 STDF 基本信息、ZIP / RAR / 7z / TAR 内部路径或 Excel 工作表名称。请按 `inspect` 返回的路径原样填写 `--member`，保留目录分隔符。例如 `--member '目录/文件名.stdf'`。选同一包的多个成员可重复 `--member`。TAR 默认读取可导入的成员，有多个可导入成员的 ZIP、RAR 和 7z 需要选定成员。单个 Excel 可用 `--sheet 'Measurements'` 选工作表。

## 分析测项

首次处理普通 CSV／Excel 时，先核对有效 INI 的文件格式、测项行列和芯片身份列。新布局可按 [INI 布局与身份列](../Skills/csv-analyzer/references/ini-layout.md)准备，再用只读分析核验一份代表文件。

直接分析文件时使用 `--file`。CSV / Excel 可用 `--ini`，未填写时使用桌面分析器上次保存的解析配置。STDF 沿用个人读取模式，未保存模式时使用 93k，也可用 `--stdf-mode standard` 或 `--stdf-mode 93k` 指定。

```bash
"$CLI" analyze --file 'D:/测试数据/常温 首测.stdf' \
  --test 101 --by-site

"$CLI" analyze --product '产品 A' --registration '从 files 结果取得的 ID' \
  --test 101 --wafer W01 --site 2 --retest last
```

- `--test` 接受测试编号或完整名称，可重复填写。默认合并 Site 与晶圆，`--by-site` 和 `--by-wafer` 可分组。用 `--site`、`--wafer` 指定具体范围。
- `--retest` 可选 `all`、`first`、`last`、`retests`。基于登记记录分析时，默认沿用产品口径，可重复指定同一步骤的登记 ID。直接多选文件时，同批同片的 STDF 自动归组；确认文件属于同一晶圆时，可用 `--same-wafer`。
- `summaries` 包含 Count、超限数、InSpec%、均值、中位数、标准差、Cpk 和显示阈值。缺少该统计值时返回 JSON 的 `null`。

## 筛选并导出

`analyze` 和 `export` 共用 `--filter`，可以按 SBIN、批次／晶圆与测项范围组合筛选。先用 `analyze` 核对样品数和测项，再用相同条件导出。使用 `--retest retests` 时，某一测项有任一次复测命中范围即满足该项条件，首测不参与匹配。样品筛选完成后，复测选择与 Fail 分类使用筛选范围内的完整芯片历史，`--site`、`--wafer` 和 `--test` 只限制最终输出。`.csv` 是可重新打开的整合 CSV，`.xlsx` 是 Fail 芯片与复测良品工作簿。 [筛选 JSON 和导出参数](../Skills/csv-analyzer/references/cli-workflows.md#筛选和导出)

```bash
"$CLI" analyze --file "$file" --ini "$ini" --filter "$filter_json" --test 101
"$CLI" export --file "$file" --ini "$ini" --filter "$filter_json" --test 101 --output 'D:/结果/整合.csv'
```

## 跨温芯片导出

产品需配置至少两个 CP 或两个 FT 测试步骤。按 `--kind CP` 或 `--kind FT` 分开扫描。批次 `--lot` 和晶圆 `--wafer` 都可省略，提供时按完整名称匹配。FT 只有启用「FT 按片号区分」后才接受跨温 `--wafer`。各次调用使用相同的产品、目录和范围。

```bash
scope=(--product '产品 A' --kind CP --lot LOT-A --wafer W01)
"$CLI" temperature-groups "${scope[@]}"
```

先核对 `result.context.steps` 的顺序、`missingIdentity` 和 `warnings`。步骤包含此类型所有已配置步骤，含非必测步骤。`result.groups` 逐组给出 `pattern`、`states` 和芯片数 `count`。P 为良品，F 为不良，M 为该温度没有可匹配的逐颗记录，U 为已测但没有 HBIN。仅当步骤顺序是常温、高温、低温时，PFF 表示常温通过且高低温均失效，PPF 表示仅低温失效。两个组合取并集，多次传入同一组合只计一次。

```bash
pick=("${scope[@]}" --pattern PFF --pattern PPF)
"$CLI" export-temperature "${pick[@]}" --mode chips --output 'D:/输出/芯片清单.xlsx'
"$CLI" export-temperature "${pick[@]}" --mode all --output 'D:/输出/三温数据.xlsx'
"$CLI" export-temperature "${pick[@]}" --mode step --step '常温' --output 'D:/输出/常温.xlsx'
"$CLI" export-temperature "${pick[@]}" --mode step --step '常温' --output 'D:/输出/常温.csv'
```

- `chips` 按组合分表，列出身份及各步骤的 SN、Site、HBIN、SBIN 和判定。`all` 另按组合和实测步骤分表，保留测试编号、单位、限值和所有测试项。
- `step` 先跨温匹配，再提取目标步骤实际参与管理判定的整条记录。步骤可用名称或 ID。XLSX 按组合分表，整合 CSV 合并所选组，适合在分析器中重读。FT 重读时沿用相同的产品 INI。
- CP 按批次、晶圆、XY 匹配。FT 默认按批次和 UUID 匹配，未配置 UUID 时按批次和原始 SN 匹配。产品 INI 的 `[ManagedProduct]` 中，`Settings` 包含 `SplitFtByWafer`，设为 `true` 时额外按片号区分。沿用产品的 HBIN、PartialPass、首末测和良品优先设置。缺少身份的记录排除并计数，指定良率不产生虚构芯片。读文件失败会终止操作。
- 返回 `chips` 为实际导出颗数，`records` 为清单行数或测量记录数，`skippedUnmeasured` 为目标温度缺测而跳过的颗数。`sheets` 为工作表名。指定组合不存在或所选温度全部未测时不写文件。已有目标需 `--overwrite`，不允许覆盖登记源文件。

## 更新产品和登记

用 `export-product` 取出当前产品 INI，用 `update-product` 加载编辑后的 Testflow 或解析配置。`edit-registration` 可改登记信息及重新定位源文件。`remove-registration` 与 `delete-product` 带 `--confirm` 后修改目录，保留源文件。`set-yield` 录入或更新物理分 Bin 良率。跨来源各有布局、工作表、成员或步骤时，用 `register --sources` 批量指定。 [维护命令和来源清单](../Skills/csv-analyzer/references/cli-workflows.md#产品和登记维护)

## 给本地 agent 调用

标准输出为一条 UTF-8 JSON。成功时读取 `ok: true` 和 `result`，失败时读取 `ok: false` 和 `error`。退出码 0 为成功，1 为处理失败，2 为参数错误，130 为取消。`--help` 输出文字帮助。文件名识别提示使用标准错误输出。

从源码构建命令行工具。

```bash
dotnet build Cli/SemiconductorCsvAnalyzer.Cli.csproj -c Release
```

为两种 Windows x64 发行包分别生成 CLI 单文件 EXE。将自带运行时 CLI 放进自带运行时包，将依赖框架 CLI 放进依赖框架包。

```bash
dotnet publish Cli/SemiconductorCsvAnalyzer.Cli.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o obj/cli-self-contained

dotnet publish Cli/SemiconductorCsvAnalyzer.Cli.csproj -c Release -r win-x64 \
  --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o obj/cli-framework-dependent
```
