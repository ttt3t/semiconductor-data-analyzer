# Semiconductor Data Analyzer

半导体测试数据分析与产品良率管理工具。此仓库提供公开下载和使用说明，源代码由私有仓库管理。

[下载最新版本](https://github.com/ttt3t/semiconductor-data-analyzer/releases/latest) · [查看全部版本](https://github.com/ttt3t/semiconductor-data-analyzer/releases)

## Windows x64

- **独立运行版**（文件名以 `self-contained.zip` 结尾）自带运行时，完整解压即可使用。
- **精简版**（文件名以 `framework-dependent.zip` 结尾）需要安装 [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/8.0)。

双击「数据分析」或「数据管理」打开对应界面。命令行程序与桌面程序在同一目录。

请在 [版本 V2.1.27 的 Assets](https://github.com/ttt3t/semiconductor-data-analyzer/releases/tag/V2.1.27) 中下载程序 ZIP。GitHub 自动生成的 Source code 压缩包只包含本仓库的公开说明文件。

- [使用手册](Docs/UserGuide.md)
- [命令行说明](Docs/CommandLine.md)
- [CSV 格式说明](Docs/CSVFormats.md)

## V2.1.27 更新

- 数据管理按测试时间区分同一芯片的首测和复测。STDF 支持逐片时间，CSV 和 Excel 使用登记时识别或填写的测试时间。系统补填时间不参与排序。
- 在「产品与测试流程 → 复测顺序」新增按芯片数判断的选项，默认关闭。时间缺失时，开启后优先把去重芯片数较多的文件作为首测。同批次、同一步骤按片比较，FT 未区分片号时按批次比较。
- 良率、跨温匹配、逐颗导出和从管理器打开的分析数据使用相同的顺序规则。时间相同或无法区分时沿用登记顺序。「良品优先」继续保留最新的良品记录。
- 升级后首次使用会清理旧版 SSD 缓存。已有产品请点击「重新计算」刷新统计，无需重新登记。

## V2.1.26 更新

- 数据管理按文件登记，按晶圆统计。CSV、Excel 和 STDF 优先读取文件内片号，缺失时使用登记片号。可手动指定单片。良率明细仅打开所选晶圆的复测记录。
- 新增「FT 按片号区分」，默认关闭。开启后在同批同片内按 UUID 或原始 SN 匹配复测和跨温数据。
- 加速 GZIP 和 ZIP 解压，新增 RAR、RAR5 和 7z 导入，改善 ZIP 中文路径识别。请使用未加密、未分卷的压缩包。
- 升版后首次运行自动清理旧 SSD 缓存，保留源文件和产品登记。请点击「重新计算」重新读取已登记文件并刷新统计，无需重新登记。

## V2.1.25 更新

- 数据管理的 CP / FT 综合良率卡片按内容调整高度，计数较长时自动换行。管理工具栏和统计口径按钮增加淡蓝底色与边框。
- 数据分析、数据管理、INI 预览和 CLI 统一使用 Sylvan.Data.Excel 读取工作簿。支持 XLS、XLSX、XLSM、XLSB、XLT、XLTX、XLTM，也可从 ZIP 和 TAR 系列压缩包中选择工作表。
- Excel 数据直接进入分析流程，省去临时 CSV。保留原有 CSV 解析和报告导出方式。

## V2.1.24 更新

- STDF 工具栏显示普通、93k / TSR 或混合模式。切换后在新窗口重新读取，保留原窗口与文件登记。重复登记有冲突时可单独更新读取模式。
- 新登记时用橙色标出沿用的批次和系统补填时间。自动 Run 对有坐标的 CP 使用晶圆与 XY，FT 和无坐标数据使用序列号。
- 直方图默认使用线性纵轴。散点图可快捷切换连线，Ctrl + 滚轮仅缩放纵轴，直接滚轮仍同时缩放两轴。锁定纵轴时显示范围外点数。
- 图表可直接切换二维和三维堆叠，三维视角可连续旋转。显示习惯可保存在本机。
- XLSX 报告可选全部测项或列筛选命中的测项，保留样品、批次、Site、晶圆及当前分析步骤的限制。
