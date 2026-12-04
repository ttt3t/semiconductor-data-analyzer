# Git Bash 命令行

从 V2.1.3 Release 下载 `SemiconductorCsvAnalyzer.Cli-V2.1.3-win-x64.zip` 后解压。Release 还提供 `csv-analyzer-skill-V2.1.3.zip`。将解压后的整个 `csv-analyzer` 目录交给支持 Agent Skills 的客户端。Skill 入口为 `SKILL.md`，随包的 `references/ini-layout.md` 提供普通 CSV／Excel 的 INI 模板和试读步骤。

`SemiconductorCsvAnalyzer.Cli.exe` 提供产品登记和测项统计。把 EXE 放到本机目录，在 Windows 的 Git Bash 中可直接运行。用引号包住含空格或中文的路径，文件参数可写成 `D:/测试数据/首测.stdf`。

```bash
CLI='/c/Tools/SemiconductorCsvAnalyzer.Cli.exe'
"$CLI" --help
```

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

```bash
"$CLI" register --product '产品 A' --step '常温' \
  --lot L01 --wafer W01 \
  --file 'D:/测试数据/常温 首测.stdf' --file 'D:/测试数据/常温 复测.stdf'

"$CLI" files --product '产品 A'
"$CLI" yield --product '产品 A'
"$CLI" yield --product '产品 A' --recalculate
```

- 每次登记属于同一个测试步骤，文件按输入顺序登记。STDF 默认读取文件内的批次、晶圆和测试时间。CSV 与 Excel 用 `--lot` 指定批次。需要手动覆盖时使用 `--lot`、`--wafer` 和 `--test-time '2026-12-04 08:30:00'`。CSV 和 Excel 沿用产品解析 INI，单次登记可用 `--ini` 指定布局。
- `register` 成功时写入产品目录和新统计。重复登记返回原 ID，`added` 为 `false`。本批选中的文件有解析失败时整批退出，保留上次目录。产品中其他已登记文件的失败数量可在 `failedFiles` 查看。
- 已运行的数据管理窗口可点击左侧「刷新产品目录」查看更新。
- `yield` 返回已保存的良率，`current` 表示结果与当前配置和源文件状态是否一致。使用 `--recalculate` 按当前源文件重新计算并保存。

用 `inspect --file` 查看 STDF 基本信息、ZIP / TAR 内部路径或 Excel 工作表名称。指定压缩包成员时填写 `--member '目录/文件名.stdf'`。选同一包的多个成员可重复 `--member`。TAR 默认读取可导入的成员，多成员 ZIP 需要选定成员。单个 Excel 可用 `--sheet 'Measurements'` 选工作表。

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

## 给本地 agent 调用

标准输出为一条 UTF-8 JSON。成功时读取 `ok: true` 和 `result`，失败时读取 `ok: false` 和 `error`。退出码 0 为成功，1 为处理失败，2 为参数错误，130 为取消。`--help` 输出文字帮助。文件名识别提示使用标准错误输出。

从源码构建命令行工具。

```bash
dotnet build Cli/SemiconductorCsvAnalyzer.Cli.csproj -c Release
```

生成自带运行时的 Windows x64 EXE。

```bash
dotnet publish Cli/SemiconductorCsvAnalyzer.Cli.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```
