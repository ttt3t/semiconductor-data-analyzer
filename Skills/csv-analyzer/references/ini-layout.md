# INI 布局与身份列

适用于 CSV Analyzer V2.1.16 CLI 的普通 CSV、文本表和 Excel。首次处理某种布局时，先看源文件，再配 INI，最后用只读的 `analyze` 核对。STDF 和软件导出的整合 CSV 已携带结构信息。

## 1. 查看源文件

1. 有 ZIP／TAR 成员时，先运行 `"$CLI" inspect --file "$file"`，定位实际成员的完整路径后，后续传给 `--member`。Excel 可用 `inspect --file "$file"` 查工作表。Excel 在压缩包内时，可用 `inspect --file "$file" --member "$member"` 查工作表。
2. 查看真实表格的标题、规格和单位行，以及头几条测试数据。Excel 可用现有表格工具，或在桌面版「设置 → 文件与布局 → 打开样本…」里选工作表。桌面版预览前 50 行和前 50 列，列标类似 A1、B2、C3，数字部分是实际列号。也可从桌面版导出已核对的 INI。
3. 普通 CSV 先确认编码、分隔符和引用字段。引号里的逗号、引号或换行均可属于单元格，用完整的 **逻辑记录** 计行。空列保留原有列位置。

本机有 Python 时，普通 CSV 可用以下只读预览打印列号。将编码和分隔符换成已试出的值，例如 `utf-8-sig`、`gb18030`、`';'` 或 Bash 的 `$'\t'`。

```bash
python - "$csv" utf-8-sig ',' <<'PY'
import csv
import itertools
import sys

path, encoding, delimiter = sys.argv[1:]
with open(path, encoding=encoding, newline="") as stream:
    reader = csv.reader(stream, delimiter=delimiter)
    for row_number, row in enumerate(itertools.islice(reader, 14), 1):
        print(f"行 {row_number} · {len(row)} 列",
              " | ".join(f"{c}={value!r}" for c, value in enumerate(row[:20], 1)))
PY
```

## 2. 由样本映射 INI

身份列号不能超过文件的实际列数。导入提示列号超出范围时，请核对提示中的参数，源文件没有该字段时填 `0`。Site 分组去除首尾空格，保留前导零。

- **文件格式** `[File]`。CSV 核对 `Encoding`、`Delimiter`、`HasQuotedFields`。Tab 写作 `Delimiter=\t`。INI 文件本身用 UTF-8 保存，可以指定 CSV 使用 GB18030 等编码。Excel 的布局位置按工作表本身填写。
- **表格布局** `[Layout]`。名称行用 `TestItemRows`，多行名称例如 `TestItemRows=1,2`。上下限、单位、编号和测项定义中的 Bin 分别用 `LowLimitRow`、`HighLimitRow`、`UnitRow`、`TestNumberRow`、`SBinRow`、`HBinRow`。确认不存在的可选行设为 `0`。
- **数据与测项列**。`DataStartRow` 是第一条测量记录，必须在所有定义行之后。`TestItemStartColumn` 是连续测项的起始列。测量列有空隙时填 `TestItemColumns=9,10,13` 这样的实际列清单。清单留空时从测项起始列读取。纯单行表头且下一行已经是数据时，可设置 `TestItemRows=1`、`DataStartRow=2`，并把不存在的定义行显式写成 `0`。
- **身份列** `[IdentityColumns]`。把原文件的 SN、X、Y、Site、Wafer、SBIN、HBIN 对应到 `SerialNumberColumn`、`XColumn`、`YColumn`、`SiteColumn`、`WaferColumn`、`SBinColumn`、`HBinColumn`。所有位置按 1 开始计数。确认列没有提供时填 `0`，避免继承默认列号而读到其他字段。产品、程序、批次所在列写在 `[PredictionContext]` 的 `ProductColumn`、`ProgramColumn`、`LotColumn`。
- **Bin 与匹配口径**。数据行的芯片 HBIN 用 `HBinColumn`，`HBinRow` 是随测项表头放置的 HBIN 定义行。芯片 SBIN 同理。登记的产品使用其自身的 HBIN／SBIN 良品规则和 CP／FT Testflow。`register --ini` 为来源保存解析配置，产品定义仍来自该产品。
- **FT 身份**。独立分析需要 FT 复测匹配时，在 `[RetestIdentity]` 选 `TestMode=FT`，有实际 UUID 测项时将其 Test Num 填到 `UuidTestNumbers`。通过登记 ID 分析时，测试模式和 UUID 编号由产品和步骤决定。UUID 留空时用同批次的原始 SN，核对原始编号及前导零。

### 示例 · 两层测项名称

下面的附注在第 11 列，实际测量在第 9、10 列。

```csv
Lot,Wafer,SN,X,Y,Site,SBIN,HBIN,Power,,Remark
,,,,,,,,VDD,IDD,
LSL,,,,,,,,0,0,
USL,,,,,,,,2,10,
Unit,,,,,,,,V,mA,
Test Num,,,,,,,,101,102,
L01,W01,0001,10,-2,1,1,1,1.20,6.50,known-good
L01,W01,0002,11,-2,2,3,5,2.50,7.20,known-fail
```

按实际布局保存 UTF-8 INI。下列数字只对应上面的样本。

```ini
[File]
Encoding=UTF-8
Delimiter=,
HasQuotedFields=true

[Layout]
TestItemRows=1,2
LowLimitRow=3
HighLimitRow=4
UnitRow=5
TestNumberRow=6
SBinRow=0
HBinRow=0
DataStartRow=7
TestItemStartColumn=9
TestItemColumns=9,10
SkipRepeatedHeaders=true

[IdentityColumns]
SerialNumberColumn=3
XColumn=4
YColumn=5
SiteColumn=6
WaferColumn=2
SBinColumn=7
HBinColumn=8

[PredictionContext]
LotColumn=1
```

同样的布局写法适用于 Excel，行号、列号对应选中的工作表。命令行对单个工作簿或 Excel 成员可用 `--sheet` 指定名称。

## 3. 试读并确认结果

1. 选一份代表文件和已知 Test Num／测项名，用候选 INI 运行只读分析。Test Num 行不存在时，用实际测项名称查询。例如 `"$CLI" analyze --file "$csv" --ini "$ini" --test 101 --by-site --by-wafer`。
2. 对于上面的样本，`result.records` 应为 2，Sites 应包含 1、2，晶圆应为 W01。测项 101 应识别为 `Power / VDD`，单位 V、LSL 0、USL 2，两个 Site 的有效样本各 1 个。合并 Site 后，Count 为 2，Fails 为 1，InSpec% 为 50。
3. 对照真实样本核验 SN、Wafer、XY、SBIN 和 HBIN 原列。测项摘要给出统计分组和测量结果。要验证芯片 Bin 的识别，可用桌面版的 BIN Table，或使用独立的测试目录和同口径产品试登记，再核对 `yield` 的总数、良品、不良、未完成及身份缺失计数。
4. 核对结果后使用明确的 `--ini` 提交正式登记。例中的批次可用 `--lot L01`。`[PredictionContext] LotColumn` 用于读取普通文件中的批次字段，CSV／Excel 登记使用 `--lot` 提交登记批次。

## 常见误配

| 现象 | 先核对 |
|---|---|
| 只识别出一列、列数错位或中文乱码 | `[File]` 的分隔符、引号字段和编码。逻辑记录跨物理换行时，重新核对行号。 |
| 第一批测试记录丢失，或 LSL／USL 行计入数据 | `DataStartRow` 和所有定义行。按实际文件显式设置缺失的定义行为 `0`。 |
| `--test 101` 找不到测项，或测项名串错 | `TestNumberRow`、`TestItemRows` 和测项列。源数据只有名称时，用完整名称查询。 |
| 显示文件名作为晶圆、生成 Run 序列号，或 Site 全部为空 | `WaferColumn`、`SerialNumberColumn`、`SiteColumn` 的真实位置。没有 Wafer 列时软件可沿用文件名。没有可用 SN 时可自动编号，生成的 Run 编号用于浏览。 |
| 良率未完成、异常偏低，或多温结果无法匹配 | 芯片数据行的 `HBinColumn`，产品的 HBIN 良品规则，以及不同温度间是否按同一 Lot／Wafer／XY 或 Lot／UUID 匹配。FT 的 UUID 未配置时按 Lot 和源 SN 匹配。 |
| 一个批次中实际有多片晶圆 | 保留真实 Wafer 列，登记时按真实批次处理。单片的 `--wafer` 可给缺少 Wafer 的单片文件指定片号。 |
| 修改 INI 后重新登记仍返回原 ID | 同一路径、来源成员、工作表、步骤、登记批次和晶圆的重复登记沿用原记录。要修正其布局，在数据管理界面编辑已有登记。 |
