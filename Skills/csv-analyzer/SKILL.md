---
name: csv-analyzer
description: 通过 Windows Git Bash 调用 SemiconductorCsvAnalyzer.Cli.exe。从 CSV、Excel、STDF 或压缩包分析测项，按 SBIN、批次／晶圆和测项范围筛选并导出数据，登记或维护 CP／FT 产品及良率，按多温度 Pass、Fail、未测组合筛选芯片并提取指定温度的测试数据。处理普通 CSV 和 Excel 时先核对 INI 布局和身份列。
metadata:
  version: "2.1.14"
  revision: "1"
---

# CSV Analyzer

## 找到命令行工具

使用 Windows x64 上的 Git Bash。两种 V2.1.14 ZIP 解压后，`SemiconductorCsvAnalyzer.Cli.exe` 与桌面 EXE、`SKILL.md`、`cli-workflows.md`、`ini-layout.md` 同处程序文件夹根目录。自带运行时包的 CLI 可直接运行，依赖框架包的 CLI 需 .NET 8 Runtime x64，Desktop Runtime 已包含它。优先使用用户给出的 EXE 路径或已设置的 `CSV_ANALYZER_CLI`，也可用 `command -v SemiconductorCsvAnalyzer.Cli.exe` 查找。将实际路径存到 `CLI`，先运行 `"$CLI" --help` 核对版本支持的命令。 [V2.1.14 Release](https://github.com/ttt3t/semiconductor-data-analyzer/releases/tag/V2.1.14)

CLI 沿用当前用户在桌面端「数据缓存设置」中选择的原有模式或 SSD 缓存模式。读取模式不需要额外命令行参数。升级后首次读取会按需重建旧缓存。SSD 缓存包含原始测量值和芯片标识，仍需保留源文件。已保存的缓存合计超过 2 GB 时自动优先清理旧文件。Test Item 主列表统计只保留在内存中。如果文件内容变动但大小和最后修改时间均保持不变，可从桌面端清理该目录的缓存后再读。

需要按芯片查看各轮数据时，在桌面分析器点击「仅复测」右侧的「复测对比」。`-re0` 只含复测芯片的首测，`-re1` 起为实际复测轮次。勾选散点图「堆叠」后依次选择各轮，用「值降序」按第一层测项的首测值统一排列。可在设置 → 统计与界面 → 图表堆叠选择二维或三维。此功能限桌面端，CLI 的 `--retest` 仍按原有口径取数。

路径示例如下。把变量中的路径替换成实际路径，并保留引号。

```bash
CLI='/c/Tools/SemiconductorCsvAnalyzer.Cli.exe'
"$CLI" --help
```

文件参数优先使用 `D:/测试数据/首测.stdf` 这一类 Windows 路径。文件名有空格或中文时整段加引号。所有数据命令会在标准输出写一条 UTF-8 JSON。以进程退出码和 JSON 的 `ok` 判断结果。成功读取 `result`，失败读取 `error.code` 和 `error.message`。退出码 1 是处理失败，2 是参数错误，130 是取消。标准错误可能包含文件名识别提示。

默认产品目录属于运行命令的 Windows 用户，与桌面数据管理共用。用户指定了另一份目录时，在相关命令中使用同一个 `--catalog` 路径。

## 普通 CSV 和 Excel 先核对 INI

登记或分析普通 CSV、TXT、TSV、Excel 时，按下列步骤确定布局。可复制的模板、带多层表头的样本和预览方法见 [INI 布局与身份列](references/ini-layout.md)。

1. **确认实际来源。** `inspect --file "$file"` 可列出 ZIP／TAR 成员或 Excel 工作表。先确定成员、工作表和所用模板，再看该表的真实单元格和几条测量记录。`inspect` 返回的是来源信息，Excel 的 `worksheets` 只列工作表，普通 CSV 的 `requiresLayout` 只说明是否需要布局。查看 STDF 元数据和读取软件导出的整合 CSV 可直接沿用文件内结构。
2. **确定生效的 INI。** `analyze --file` 和 `export --file` 优先用 `--ini`，省略时用当前 Windows 用户的 `%LOCALAPPDATA%\SemiconductorCsvAnalyzer\last_config.ini`。`register` 省略 `--ini` 时用产品默认解析配置。文件布局不同时，可以用 `register --sources` 逐来源指定 INI，也可以分次登记。按登记 ID 分析和导出时沿用产品及各来源的配置。
3. **按真实表格填写行与列。** `[File]` 核对 CSV 编码、分隔符和引号字段。`[Layout]` 核对 `TestItemRows`、`DataStartRow`、`TestItemStartColumn` 和 LSL、USL、单位、Test Num 等所在行。名称和数据行号均从 1 开始。多行名称用逗号分隔，缺失的可选定义行填 `0`。测项列之间夹着备注或身份等非测量字段时，用 `TestItemColumns` 写明实际测量列。
4. **逐一核对身份列。** `[IdentityColumns]` 分别检查 `SerialNumberColumn`、`XColumn`、`YColumn`、`SiteColumn`、`WaferColumn`、`SBinColumn` 和 `HBinColumn`。列号从 1 开始，字段确实缺失才填 `0`。普通文件做独立分析时，可用 `[PredictionContext]` 的 `LotColumn` 读批次列。登记到产品时用 `--lot` 指定登记批次。CP 多温匹配要核对 Lot、Wafer、XY；FT 要核对配置的 UUID 测项，UUID 留空时核对原始 SN。产品良率要核对芯片行的 HBIN 列和产品的良品 Bin 配置。
5. **先试读，再登记。** 用确认过的候选 INI，选一份代表文件和已知测项运行 `analyze --file`。把 `result.records`、`result.sites`、`result.wafers`、`summaries` 的测项名、编号、单位、阈值和有效样本数跟样本对照，并查看 `warnings`。`ok: true` 表示命令完成，行列映射要通过实际值核验。发现列错位时，修改候选副本后重跑；对于没有核对过的不同布局，先查看新样本。

```bash
"$CLI" analyze --file "$file" --ini "$ini" --test "$known_test" --by-site --by-wafer
```

分析单个 Excel 工作表时加 `--sheet "$sheet"`。试读原始采样数量时，配置未开启良品优先可用 `--retest all`。`result.records` 是原始记录数，`selectedRecords` 是复测选择后的记录数，`summaries[].count` 是该测项分组可用于统计的有效数值数。

## 选择工作流

### 查看来源或登记文件

- 用户只关心 STDF 的批次、晶圆和测试时间，运行 `"$CLI" inspect --file "$file"`，读取 `result.metadata.lotId`、`waferIds` 和 `testTime`。
- 遇到 ZIP 或 TAR，先用 `inspect` 查成员完整路径，用 `--member` 选中指定成员。同一压缩包可重复填写 `--member`。TAR 默认读取可导入成员，多成员 ZIP 需要显式选择。
- 遇到 Excel，先用 `inspect` 查工作表并按该工作表核对布局。用户指定工作表时通过 `--sheet` 传入名称，其他情况下使用首个可见工作表。
- 登记已有产品前先跑 `products`，在输出的 `products[].steps` 中核对产品、步骤、CP／FT 和温度，优先传产品 ID 和步骤 ID。名称有歧义时根据用户给出的温度或 ID 确定。
- 用户要求创建产品时，可执行 `"$CLI" create-product --name "$product_name" --ini "$product_ini"`。从桌面端导出的产品 INI 会带入 Testflow；普通解析 INI 创建常温步骤，可用 `--kind FT` 指定类型。

```bash
"$CLI" products
```

登记 STDF 时可从文件读取批次。普通 CSV 或 Excel 用已经核对的布局和实际批次登记。

```bash
"$CLI" register --product "$product_id" --step "$step_id" --file "$file"
"$CLI" register --product "$product_id" --step "$step_id" --file "$csv" --ini "$ini" --lot "$lot"
"$CLI" files --product "$product_id"
"$CLI" yield --product "$product_id"
```

- `register` 对同一步骤可重复使用 `--file`，文件顺序用于同温复测。不同温度分别登记到对应步骤。
- STDF 可读取文件内的批次、晶圆和时间。CSV／Excel 或缺少批次的 STDF 需要传 `--lot`。需要按用户给定值覆盖时，可传 `--wafer`、`--test-time` 或 `--ini`。CP 跨温匹配使用批次、晶圆、XY，FT 使用批次及配置的 UUID，UUID 留空时用批次及原始 SN。
- `register` 会写入目录并计算良率。检查 `result.registrations` 的 `registrationId`、`added`、`lot` 和 `wafer`，以及 `failedFiles`。重复登记返回原 ID。选中文件解析失败时整批退出。用 `edit-registration` 修正已登记文件的 INI 或路径，保留原登记 ID。
- `yield` 默认读取已保存的结果。在 `result.yields` 核对总数、良品、不良、未完成、缺温、身份缺失及 `yieldPercent`。用户需要按当前数据更新统计时，用 `yield --recalculate` 后核对 `current`、`failedFiles` 和 `fileStatuses`。只有 `current=true` 且 `failedFiles=0` 才能按最新完整结果汇报。`usingPreviousResult=true` 时说明本次读取失败，显示的是 `calculatedUtc` 对应的上次完整结果。解除文件占用或修正来源后再重算。

### 分析测项

临时查看文件用 `--file`。已登记的数据用 `files` 查 `registrationId`，再按登记 ID 分析。同一步骤可重复传入 `--registration` 合并分析，保留产品的解析配置和文件登记顺序。

```bash
"$CLI" analyze --file "$csv" --ini "$ini" --test 101 --by-site
"$CLI" analyze --product "$product_id" --registration "$registration_id" \
  --test "$test_id_or_name" --wafer "$wafer" --site "$site" --retest last
```

- `--test` 可用编号或完整名称，可重复。对测项多的文件优先传入用户要看的测项。默认汇总 Site 和晶圆；用 `--by-site`、`--by-wafer` 分组，或用 `--site`、`--wafer` 选范围。
- 独立文件的 CSV／Excel 用 `--ini` 指定布局，或沿用桌面分析器上次保存的配置。STDF 沿用个人读取模式，未保存选择时默认 93k。需要指定读取方式时用 `--stdf-mode standard` 或 `93k`。
- 复测选项为 `all`、`first`、`last`、`retests`。启用良品优先的配置使用 `last`。
- 从 `result.summaries` 读取 `testNumber`、`testItem`、`site`、`wafer`、`count`、`fails`、`inSpecPercent` 和 `mean` 等。汇报时注明测项、晶圆、Site、复测口径和分母。用 `yieldPercent` 表达产品良率，用 `inSpecPercent` 表达单个测项的规格内比例。遇到 `null` 时说明该值缺失。保留影响结果的警告或文件失败信息。

### 筛选并导出数据

按 SBIN、批次／晶圆、测项范围或偏差筛选样品时，先读 [筛选 JSON 与导出](references/cli-workflows.md#筛选和导出)，用 `analyze --filter` 检查 `filteredRecords`、`selectedRecords` 和目标测项。用同一输入和筛选文件运行 `export --output`。`.csv` 生成可重新打开的整合数据，`.xlsx` 生成 Fail 芯片和复测良品两张工作表。用 `--test` 限制写出的测项。已有输出文件需要显式 `--overwrite`。

### 按跨温结果导出芯片

用户要找常温通过、高低温失效或指定温度失效的芯片时，使用 [跨温芯片导出](references/cli-workflows.md#跨温芯片导出)。先运行 `temperature-groups --product "$product" --kind CP`（FT 改用 FT），读取 `result.context.steps`、`warnings`、`missingIdentity` 及 `groups`。依实际步骤顺序生成组合，不要默认温度排序。P 为良品，F 为不良，M 为没有逐颗记录，U 为缺 HBIN。区分两温均失效和任一温失效。不要把 M、U 计作 F。

使用相同范围调用 `export-temperature`，每个实际出现的目标组合传一次 `--pattern`。只要名单用 `--mode chips`，全部温度测量用 `--mode all`。如用户要研究这些芯片的常温数据，用 `--mode step --step 常温`，按需输出 XLSX 或可重读 CSV。核对返回的实际颗数和跳过数，再向用户报告。若需继续分析 FT，使用相同产品的 INI 保持身份规则一致。

若用户希望在桌面分析器中直接比较各温度，进入「数据管理 → 跨温芯片」，勾选组合后点「合并跨温查看」。双击「导出」表头可全选当前范围，再次双击取消。分析器用「步骤/温度」列筛选，同一芯片的 Run 值按步骤对齐。命令行的 `--mode all` 用于导出全部温度工作簿。交互式合并查看由桌面端提供。

### 维护产品和批量登记

先用 `products` 和 `files` 核对产品、步骤和登记 ID。不同来源需要不同成员、工作表、布局、批次、时间或步骤时，用 `register --sources`。更改 Testflow 时先 `export-product`，在 INI 副本中编辑并保留已登记步骤的 ID，再 `update-product`。登记操作及指定良率示例见 [目录维护](references/cli-workflows.md#产品和登记维护)。`remove-registration` 和 `delete-product` 会移除目录记录，只有用户已指定删除范围时才传 `--confirm`，原始数据文件会保留。
