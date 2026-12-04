---
name: csv-analyzer
description: 通过 Windows Git Bash 调用 SemiconductorCsvAnalyzer.Cli.exe，读取 STDF 批次和晶圆信息，登记半导体测试文件、计算 CP 或 FT 良率，以及按测项、Site、晶圆和复测口径分析 CSV、Excel、STDF、ZIP 或 TAR 数据。用户要求给产品导入测试数据、查询已有登记、比较首测与末测、查看超限或良率时使用。
compatibility: Windows x64、Git Bash 和 CSV Analyzer V2.1.3 的命令行包。运行命令的 Windows 用户需要能访问输入文件及所用产品目录。
metadata:
  version: "2.1.3"
---

# CSV Analyzer

## 找到命令行工具

使用本机 Windows 上的 Git Bash。优先使用用户给出的 EXE 路径或已设置的 `CSV_ANALYZER_CLI`。否则执行 `command -v SemiconductorCsvAnalyzer.Cli.exe`，也可检查当前目录中已解压的 EXE。将实际路径存到 `CLI` 并运行 `"$CLI" --help` 核对可用命令。EXE 来自 V2.1.3 Release 的 `SemiconductorCsvAnalyzer.Cli-V2.1.3-win-x64.zip`。

路径示例如下。把变量中的路径替换成实际路径，并保留引号。

```bash
CLI='/c/Tools/SemiconductorCsvAnalyzer.Cli.exe'
"$CLI" --help
```

文件参数优先使用 `D:/测试数据/首测.stdf` 这一类 Windows 路径。文件名有空格或中文时整段加引号。所有数据命令会在标准输出写一条 UTF-8 JSON；以进程退出码和 JSON 的 `ok` 判断结果。成功读取 `result`，失败读取 `error.code` 和 `error.message`。退出码 1 是处理失败，2 是参数错误，130 是取消。标准错误可能包含文件名识别提示。

默认产品目录属于运行命令的 Windows 用户，与桌面数据管理共用。用户指定了另一份目录时，在相关命令中使用同一个 `--catalog` 路径。

## 选择工作流

### 查看来源或登记文件

- 用户只关心 STDF 的批次、晶圆和测试时间，运行 `"$CLI" inspect --file "$file"`，读取 `result.metadata.lotId`、`waferIds` 和 `testTime`。
- 遇到 ZIP 或 TAR，先用 `inspect` 查成员完整路径，用 `--member` 选中指定成员。同一压缩包可重复填写 `--member`。TAR 默认读取可导入成员，多成员 ZIP 需要显式选择。
- 遇到 Excel，先用 `inspect` 查工作表。用户指定工作表时通过 `--sheet` 传入名称，其他情况下使用首个可见工作表。
- 登记已有产品前先跑 `products`，在输出的 `products[].steps` 中核对产品、步骤、CP／FT 和温度，优先传产品 ID 和步骤 ID。名称有歧义时根据用户给出的温度或 ID 确定。
- 用户要求创建产品时，可执行 `"$CLI" create-product --name "$product_name" --ini "$product_ini"`。从桌面端导出的产品 INI 会带入 Testflow；普通解析 INI 创建常温步骤，可用 `--kind FT` 指定类型。

```bash
"$CLI" products
"$CLI" register --product "$product_id" --step "$step_id" --file "$file"
"$CLI" files --product "$product_id"
"$CLI" yield --product "$product_id"
```

- `register` 对同一步骤可重复使用 `--file`，文件顺序用于同温复测。不同温度分别登记到对应步骤。
- STDF 可读取文件内的批次、晶圆和时间。CSV／Excel 或缺少批次的 STDF 需要传 `--lot`。需要按用户给定值覆盖时，可传 `--wafer`、`--test-time` 或 `--ini`。CP 跨温匹配使用批次、晶圆、XY，FT 使用批次及配置的 UUID，UUID 留空时用批次及原始 SN。
- `register` 会写入目录并计算良率。检查 `result.registrations` 的 `registrationId`、`added`、`lot` 和 `wafer`，以及 `failedFiles`。重复登记会返回原 ID。选中文件解析失败时整批退出。
- `yield` 默认读取已保存的结果。在 `result.yields` 核对总数、良品、不良、未完成、缺温、身份缺失及 `yieldPercent`。用户需要按当前数据更新统计时，用 `yield --recalculate` 后核对 `current` 和 `fileStatuses`。

### 分析测项

临时查看文件用 `--file`。已登记的数据用 `files` 查 `registrationId`，再按登记 ID 分析。同一步骤可重复传入 `--registration` 合并分析，保留产品的解析配置和文件登记顺序。

```bash
"$CLI" analyze --file "$file" --test 101 --by-site
"$CLI" analyze --product "$product_id" --registration "$registration_id" \
  --test "$test_id_or_name" --wafer "$wafer" --site "$site" --retest last
```

- `--test` 可用编号或完整名称，可重复。对测项多的文件优先传入用户要看的测项。默认汇总 Site 和晶圆；用 `--by-site`、`--by-wafer` 分组，或用 `--site`、`--wafer` 选范围。
- 独立文件的 CSV／Excel 用 `--ini` 指定布局，或沿用桌面分析器上次保存的配置。STDF 沿用个人读取模式，未保存选择时默认 93k。需要指定读取方式时用 `--stdf-mode standard` 或 `93k`。
- 复测选项为 `all`、`first`、`last`、`retests`。启用良品优先的配置使用 `last`。
- 从 `result.summaries` 读取 `testNumber`、`testItem`、`site`、`wafer`、`count`、`fails`、`inSpecPercent` 和 `mean` 等。汇报时注明测项、晶圆、Site、复测口径和分母。用 `yieldPercent` 表达产品良率，用 `inSpecPercent` 表达单个测项的规格内比例。遇到 `null` 时说明该值缺失。保留影响结果的警告或文件失败信息。
