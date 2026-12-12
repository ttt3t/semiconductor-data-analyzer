# 组合筛选、导出与目录维护

这些功能需要 `--help` 已列出相应命令的 CLI。示例里的 `CLI` 指向实际运行的 EXE，`product`、`step` 和 `registration` 使用 `products`、`files` 返回的 ID。测试或自动化用 `--catalog` 指定独立目录，修改后可用 `files` 和 `yield` 核对；桌面窗口用「刷新产品目录」读取变更。

## 筛选和导出

`--filter` 接受 UTF-8 JSON 文件。以下例子保留 LOT-A 的 W01、LOT-B 的全部晶圆，再限制 SBIN 和测项范围。`match` 为 `intersection`（默认）或 `union`，只控制多个测项范围之间的关系。SBIN、批次／晶圆和测项范围这三组条件取交集。省略或留空的组不限范围。`wafer` 使用分析结果中的晶圆 ID，跨批次合并时按返回值核对其前缀。

```json
{
  "match": "intersection",
  "sBins": ["1", "5"],
  "locations": [{"lot": "LOT-A", "wafer": "W01"}, {"lot": "LOT-B"}],
  "ranges": [
    {"test": "101", "minimum": 0, "maximum": 5},
    {"test": "Leakage", "outside": true, "maximum": 0.2}
  ]
}
```

范围的 `test` 必须唯一匹配编号或完整名称。边界包含等号，只写一侧表示单边。`outside` 取区间外。范围和偏差数值使用**导入合并后的测项单位**，与显示自动切换出的前缀可能不同。一个范围可用 `deviation` 替代 `minimum`／`maximum`。

```json
{"ranges":[{"test":"101","deviation":{"calculation":"relative","baseline":"median","negative":5,"positive":10}}]}
```

- `absolute` 使用测项单位，`relative` 使用百分数。基准可选 `mean`、`median`、`waferMean`、`specCenter`、`custom` 或 `golden`。`custom` 填 `reference`。`golden` 填已核对的 `reference`，或用 `goldenRun` 指定合并输入中从 1 开始的原始记录序号。`negative` 和 `positive` 分别是下方、上方的非负偏差，可只填一侧。
- `standardDeviation` 用 `negative` 传非负 σ 倍数，服务用实测均值计算对称区间。样品范围会使用所选复测口径计算，范围筛选后再进行统计或导出。设置良品优先时使用 `--retest last`。
- `records` 是输入原始记录数，`filteredRecords` 是样品筛选后的原始记录数，`selectedRecords` 是复测选择后的记录数。`--test`、`--site`、`--wafer` 在复测选择后限制最终统计和导出范围。Fail 分类基于样品筛选后的完整芯片历史，跨 Site 的初测失败可能已在其他 Site 转良。FT 多文件分析请检查 `warnings` 中的 UUID 缺失数量及对应来源。

```bash
"$CLI" analyze --product "$product" --registration "$registration" \
  --filter "$filter_json" --test 101 --retest last
"$CLI" export --product "$product" --registration "$registration" \
  --filter "$filter_json" --test 101 --retest last --output 'D:/结果/整合.csv'
"$CLI" export --file "$stdf" --retest all --output 'D:/结果/Fail和复测良品.xlsx'
```

`export` 支持 `analyze` 同样的文件来源与登记 ID。输出目录应已存在。格式可从扩展名推断，也可用 `--format csv` 或 `--format fail-xlsx` 指定。可用 `--outlier-sigma` 剔除超过指定 σ 的测量点。检查 `result.path`、`records`，以及 XLSX 的 `failChips`、`retestGoodChips`。整合 CSV 可用 `analyze --file` 重新读取，无须布局 INI。复核 FT 时仍需传入相同身份配置的 `--ini`。Fail XLSX 依据原始 HBIN 及良品配置判定芯片类别，测项范围用于筛选样品。该格式在没有 Fail 或复测良品时返回处理失败。

## 产品和登记维护

```bash
"$CLI" export-product --product "$product" --output "$product_ini"
"$CLI" update-product --product "$product" --ini "$edited_ini"
"$CLI" update-product --product "$product" --name '新产品名'
"$CLI" edit-registration --product "$product" --registration "$registration" \
  --file "$new_path" --lot LOT-A --wafer W01 --ini "$layout_ini"
"$CLI" remove-registration --product "$product" --registration "$registration" --confirm
"$CLI" delete-product --product "$product" --confirm
```

- 导出的产品 INI 包含 `[ManagedProduct]` 和 `[TestFlow]`。调整步骤顺序、名称、温度或必测状态时，保留已登记步骤的 `Id`，新增步骤使用唯一 ID。只更新解析布局和 Bin 配置时，也可传普通 INI，保留上层产品和流程设置。产品 INI 的复测、良品优先、PartialPass、UUID 与测项匹配规则随更新读取。
- 一条登记修改后保留原 ID 和所在顺序。`--file` 可重新定位源文件，`--member`、`--sheet` 可改来源选择，`--step` 可迁移普通登记。`--default-ini` 恢复使用产品默认布局，`--clear-wafer` 清掉登记的晶圆覆盖。修改指定良率的步骤或数值使用 `set-yield`。
- `remove-registration` 可重复传 ID，只移除对应登记并更新统计。`delete-product` 移除产品、登记和统计。两者保留原文件。对使用 `--overwrite` 导出的 INI 副本，旧文件保存在同目录的 `.bak`。

### 每个来源使用单独配置

`register --sources` 读取 UTF-8 JSON 数组，每项必填 `path`、`step`，可选 `member`、`sheet`、`lot`、`wafer`、`testTime`、`ini`、`stdfMode`。相对 `path` 和 `ini` 以清单文件所在目录为基准。使用 `/` 书写 Windows 路径可避免 JSON 的反斜杠转义。数组顺序即登记顺序。对同一压缩包选择多个成员时，每个成员占一项。

```json
[
  {"path":"测试包.zip","member":"CP/首测.xlsx","sheet":"Measurements","step":"常温","lot":"LOT-A","wafer":"W01","ini":"布局/Excel.ini"},
  {"path":"复测.xlsx","sheet":"Retest","step":"常温","lot":"LOT-A","wafer":"W01","ini":"布局/复测.ini"},
  {"path":"高温.stdf","step":"高温","stdfMode":"93k"}
]
```

```bash
"$CLI" register --catalog "$catalog" --product "$product" --sources "$sources_json"
```

清单内任一来源选择或解析失败时整批回退。重复登记会返回已有 ID 和 `added: false`。要更新该登记的配置或时间，使用 `edit-registration`。直接登记同布局的一组文件仍可用 `--step` 和多个 `--file`。

### 指定物理分 Bin 良率

以下示例登记 CP 的某个步骤和实测多温综合值。`--combined CP` 或 `--combined FT` 表示实际测得的综合结果。可填总数和良品数，或填 0–100 的百分比；CP 需要晶圆号。传 `--registration` 可修正原指定值，省略时新增一条。`--origin` 可记录用户提供的结果来源。

```bash
"$CLI" set-yield --product "$product" --step "$step" --lot LOT-A --wafer W01 --total 200 --good 190
"$CLI" set-yield --product "$product" --combined CP --lot LOT-A --wafer W01 --percent 93.5
"$CLI" set-yield --product "$product" --registration "$registration" --percent 94.0
"$CLI" yield --product "$product"
```
