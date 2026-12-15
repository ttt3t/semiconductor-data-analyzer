#!/usr/bin/env bash
set -euo pipefail

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
app=${SDA_TEST_CLI:-}
if [[ -z "$app" ]]; then
    dotnet build "$root/Cli/SemiconductorCsvAnalyzer.Cli.csproj" -c Release -o "$fixture/cli"
    app="$fixture/cli/SemiconductorCsvAnalyzer.Cli"
    if [[ -f "$app.exe" ]]; then app="$app.exe"; fi
elif command -v cygpath >/dev/null; then
    app=$(cygpath -u -- "$app")
fi

cat > "$fixture/layout.ini" <<'INI'
[Layout]
TestItemRows=1
LowLimitRow=2
HighLimitRow=3
TestNumberRow=4
UnitRow=0
SBinRow=0
HBinRow=0
DataStartRow=5
TestItemStartColumn=8

[IdentityColumns]
SerialNumberColumn=1
XColumn=2
YColumn=3
SiteColumn=4
SBinColumn=5
HBinColumn=6
WaferColumn=7
INI

cat > "$fixture/常温 first.csv" <<'CSV'
SN,X,Y,Site,SBIN,HBIN,Wafer,Voltage
LSL,,,,,,,0
USL,,,,,,,10
Test Num,,,,,,,101
001,1,1,1,1,1,W01,2
002,2,1,2,5,5,W01,12
CSV

cat > "$fixture/常温 retest.csv" <<'CSV'
SN,X,Y,Site,SBIN,HBIN,Wafer,Voltage
LSL,,,,,,,0
USL,,,,,,,10
Test Num,,,,,,,101
002,2,1,2,1,1,W01,4
CSV
printf 'invalid\n' > "$fixture/invalid.csv"

catalog="$fixture/catalog.json"
"$app" create-product --catalog "$catalog" --name 'CLI 产品' --ini "$fixture/layout.ini" > "$fixture/create.json"
"$app" products --catalog "$catalog" > "$fixture/products.json"
"$app" register --catalog "$catalog" --product 'CLI 产品' --step 常温 --lot LOT-A \
    --file "$fixture/常温 first.csv" --file "$fixture/常温 retest.csv" > "$fixture/register.json"
"$app" register --catalog "$catalog" --product 'CLI 产品' --step 常温 --lot LOT-A \
    --file "$fixture/常温 first.csv" > "$fixture/duplicate.json"
"$app" files --catalog "$catalog" --product 'CLI 产品' > "$fixture/files.json"
"$app" yield --catalog "$catalog" --product 'CLI 产品' > "$fixture/yield.json"
"$app" analyze --file "$fixture/常温 first.csv" --ini "$fixture/layout.ini" --test 101 > "$fixture/direct.json"
cp "$catalog" "$fixture/unchanged.json"
if "$app" register --catalog "$catalog" --product 'CLI 产品' --step 常温 --lot LOT-B \
    --file "$fixture/常温 first.csv" --file "$fixture/invalid.csv" > "$fixture/failure.json"; then
    echo 'Expected the invalid batch to fail' >&2
    exit 1
fi
cmp "$catalog" "$fixture/unchanged.json"

"${SDA_TEST_PYTHON:-python3}" - "$fixture" "$app" <<'PY'
from pathlib import Path
import gzip
import csv
import json
import struct
import subprocess
import sys
from xml.etree import ElementTree
from zipfile import ZipFile

folder = Path(sys.argv[1])
app = sys.argv[2]

def result(name):
    response = json.loads((folder / f"{name}.json").read_text(encoding="utf-8"))
    assert response["ok"], response
    return response["result"]

def run(*args):
    process = subprocess.run([app, *map(str, args)], capture_output=True, text=True, encoding="utf-8")
    response = json.loads(process.stdout)
    assert process.returncode == 0 and response["ok"], response
    return response["result"]

def fails(code, *args):
    process = subprocess.run([app, *map(str, args)], capture_output=True, text=True, encoding="utf-8")
    response = json.loads(process.stdout)
    assert process.returncode == code and not response["ok"], response

def cells(zip_file, sheet):
    doc = ElementTree.fromstring(zip_file.read(f"xl/worksheets/sheet{sheet}.xml"))
    return [["".join(c.itertext()) for c in row] for row in doc.findall(".//{*}row")]

created = result("create")
products = result("products")["products"]
assert products[0]["id"] == created["id"] and products[0]["steps"][0]["name"] == "常温"
ids = [row["registrationId"] for row in result("register")["registrations"]]
assert len(set(ids)) == 2 and result("register")["failedFiles"] == 0
assert result("duplicate")["registrations"][0]["registrationId"] == ids[0]
assert not result("duplicate")["registrations"][0]["added"]
assert [row["registrationId"] for row in result("files")["files"]] == ids
snapshot = result("yield")
assert snapshot["current"] and any(row["isCombined"] and row["total"] == 2 and row["good"] == 2 for row in snapshot["yields"])
row = result("direct")["summaries"][0]
assert row["count"] == 2 and row["fails"] == 1 and row["inSpecPercent"] == 50
assert json.loads((folder / "failure.json").read_text(encoding="utf-8"))["error"]["code"] == "operation_failed"

common = ["analyze", "--catalog", folder / "catalog.json", "--product", created["id"],
          "--registration", ids[1], "--registration", ids[0], "--test", "101", "--site", "2", "--wafer", "W01"]
last = run(*common)
first = run(*common, "--retest", "first")
assert last["sources"][0]["registrationId"] == ids[0]
assert last["summaries"][0]["mean"] == 4 and last["summaries"][0]["fails"] == 0
assert first["summaries"][0]["mean"] == 12 and first["summaries"][0]["fails"] == 1
assert last["summaries"][0]["site"] == "2" and last["summaries"][0]["wafer"] == "W01"

archive = folder / "数据.zip"
with ZipFile(archive, "w") as output:
    output.write(folder / "常温 first.csv", "a/first.csv")
    output.write(folder / "常温 retest.csv", "b/retest.csv")
assert run("inspect", "--file", archive)["members"] == ["a/first.csv", "b/retest.csv"]
selected = run("analyze", "--file", archive, "--member", "b/retest.csv", "--ini", folder / "layout.ini", "--test", "101")
assert selected["summaries"][0]["mean"] == 4

workbook = folder / "测试数据.xlsx"
ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
package = "http://schemas.openxmlformats.org/package/2006/relationships"
with ZipFile(workbook, "w") as output:
    output.writestr("xl/workbook.xml", f'<workbook xmlns="{ns}" xmlns:r="{rel}"><sheets>'
        '<sheet name="Hidden" sheetId="1" state="hidden" r:id="r1"/>'
        '<sheet name="Measurements" sheetId="2" r:id="r2"/></sheets></workbook>')
    output.writestr("xl/_rels/workbook.xml.rels", f'<Relationships xmlns="{package}">'
        f'<Relationship Id="r1" Type="{rel}/worksheet" Target="worksheets/a.xml"/>'
        f'<Relationship Id="r2" Type="{rel}/worksheet" Target="worksheets/b.xml"/></Relationships>')
    for member, measured in (("a", "15"), ("b", "6")):
        rows = [("SN", "X", "Y", "Site", "SBIN", "HBIN", "Wafer", "Voltage"),
                ("LSL", "", "", "", "", "", "", "0"), ("USL", "", "", "", "", "", "", "10"),
                ("Test Num", "", "", "", "", "", "", "101"), ("003", "3", "1", "2", "1", "1", "W01", measured)]
        xml_rows = [f'<row r="{i}">' + ''.join(f'<c r="{chr(65 + j)}{i}" t="inlineStr"><is><t>{v}</t></is></c>'
                for j, v in enumerate(row) if v) + '</row>' for i, row in enumerate(rows, 1)]
        output.writestr(f"xl/worksheets/{member}.xml", f'<worksheet xmlns="{ns}"><sheetData>' + ''.join(xml_rows) + '</sheetData></worksheet>')
assert run("inspect", "--file", workbook)["worksheets"][0]["hidden"]
sheet = run("register", "--catalog", folder / "catalog.json", "--product", created["id"], "--step", "常温",
            "--lot", "LOT-EXCEL", "--file", workbook)["registrations"][0]
assert sheet["worksheet"] == "Measurements"
assert run("analyze", "--catalog", folder / "catalog.json", "--product", created["id"], "--registration",
           sheet["registrationId"], "--test", "101")["summaries"][0]["mean"] == 6

stdf = folder / "wafer.stdf.gz"
def st_record(kind, sub, data):
    return struct.pack("<HBB", len(data), kind, sub) + data
def string(value):
    return bytes((len(value),)) + value.encode("ascii")

with gzip.open(stdf, "wb") as stream:
    stream.write(st_record(0, 10, bytes((2, 4))))
    strings = b"".join(string(value) for value in ("LOT-STDF", "PRODUCT", "NODE", "TESTER", "JOB", "REV"))
    stream.write(st_record(1, 10, struct.pack("<IIBcccHc", 0, 0, 1, b"P", b" ", b" ", 0, b" ") + strings))
    stream.write(st_record(2, 10, struct.pack("<BBI", 1, 1, 1) + string("W02")))
    stream.write(st_record(5, 10, bytes((1, 1))))
    stream.write(st_record(15, 10, struct.pack("<IBBBBf", 101, 1, 1, 0, 0, 2.25) + string("Voltage") + string("")))
    stream.write(st_record(5, 20, struct.pack("<BBBHHHhhI", 1, 1, 0, 1, 1, 1, 3, -2, 0) + string("SN1")))
    stream.write(st_record(2, 20, struct.pack("<BBIIIIII", 1, 1, 1, 1, 1, 1, 1, 1) + string("W02")))
    stream.write(st_record(1, 20, struct.pack("<Ic", 1, b" ")))
meta = run("inspect", "--file", stdf)["metadata"]
assert meta["lotId"] == "LOT-STDF" and meta["waferIds"] == ["W02"]
reg = run("register", "--catalog", folder / "catalog.json", "--product", created["id"], "--step", "常温", "--file", stdf)
assert reg["registrations"][0]["lot"] == "LOT-STDF" and reg["registrations"][0]["wafer"] == "W02"
assert run("analyze", "--file", stdf, "--test", "101")["summaries"][0]["mean"] == 2.25
print("PASS CLI registration, saved yield, Bash arguments, retests, ZIP and Excel selection, STDF metadata, and atomic failure")

catalog_path = folder / "catalog.json"
product_args = ["--catalog", catalog_path, "--product", created["id"]]
filter_path = folder / "筛选.json"
filter_path.write_text(json.dumps({"sBins": ["01"], "locations": [{"lot": "LOT-A", "wafer": "W01"}],
    "ranges": [{"test": "101", "minimum": 3, "maximum": 5}]}), encoding="utf-8")
source_args = [*product_args, "--registration", ids[0], "--registration", ids[1], "--test", "101"]
filtered = run("analyze", *source_args, "--filter", filter_path)
assert (filtered["records"], filtered["filteredRecords"], filtered["selectedRecords"]) == (3, 1, 1), filtered
assert filtered["summaries"][0]["mean"] == 4

integrated = folder / "整合.csv"
assert run("export", *source_args, "--filter", filter_path, "--site", "2", "--output", integrated)["records"] == 1
reopened = run("analyze", "--file", integrated, "--test", "101")["summaries"][0]
assert (reopened["mean"], reopened["lowLimit"], reopened["highLimit"]) == (4, 0, 10)
fails(2, "export", *source_args, "--filter", filter_path, "--output", integrated)
fails(2, "export", *source_args, "--output", folder / "常温 first.csv", "--overwrite")

filter_path.write_text(json.dumps({"ranges": [{"test": "101", "deviation": {
    "calculation": "absolute", "baseline": "golden", "goldenRun": 3, "negative": 0, "positive": 0}}]}), encoding="utf-8")
assert run("analyze", *source_args, "--filter", filter_path, "--retest", "all")["filteredRecords"] == 1
filter_path.write_text('{"locations":[{"lot":"LOT-A","waver":"W01"}]}', encoding="utf-8")
fails(2, "analyze", *source_args, "--filter", filter_path)

fail_book = folder / "Fail和复测良品.xlsx"
failed = run("export", *source_args, "--retest", "all", "--output", fail_book)
assert failed["failChips"] == 0 and failed["retestGoodChips"] == 1 and failed["records"] == 2, failed
with ZipFile(fail_book) as saved:
    names = [s.attrib["name"] for s in ElementTree.fromstring(saved.read("xl/workbook.xml")).iter(f"{{{ns}}}sheet")]
    assert len(names) == 2 and "复测良品" in names[1], names

ft_ini = folder / "FT配置.ini"
ft_ini.write_text((folder / "layout.ini").read_text().replace("UnitRow=0", "UnitRow=5").replace("DataStartRow=5", "DataStartRow=6")
    + "\n[RetestIdentity]\nTestMode=FT\nUuidTestNumbers=101\n[PredictionContext]\nLot=LOT-FT\n", encoding="utf-8")
ft_args = ["--ini", ft_ini, "--retest", "all"]
for name, unit, original in (("FT-a.csv", "A", "000001"), ("FT-b.csv", "V", "000002")):
    file = folder / name
    file.write_text("SN,X,Y,Site,SBIN,HBIN,Wafer,UUID\nLSL,,,,,,,N/A\nUSL,,,,,,,10\nTest Num,,,,,,,101\n"
                    f"Unit,,,,,,,{unit}\n1,1,1,1,1,1,W01,{original}\n", encoding="utf-8")
    ft_args += ["--file", file]
ft_export = folder / "FT整合.csv"
run("export", *ft_args, "--output", ft_export)
ft_roundtrip = run("analyze", "--ini", ft_ini, "--file", ft_export, "--retest", "all")
assert ft_roundtrip["summaries"] == run("analyze", *ft_args)["summaries"]
assert len(ft_roundtrip["summaries"]) == 2 and all(row["lsl"] == "N/A" for row in ft_roundtrip["summaries"])
with ft_export.open(encoding="utf-8-sig", newline="") as source:
    exported = list(csv.reader(source))
    assert exported[0][0] == "#CSVAnalyzerIntegrated" and exported[0][1] == "6"
    header = next(row for row in exported if row and row[0] == "Wafer" and "FtUuid" in row)
    uid = header.index("FtUuid")
    assert [row[uid] for row in exported[exported.index(header) + 1:] if not row[0].startswith("#")] == ["000001", "000002"]

# A Site or wafer restriction applies after retest selection. Keep full history for HBIN and test order.
layout = folder / "layout.ini"
base_ini = layout.read_text(encoding="utf-8")
cross = folder / "cross-site.csv"
columns = "SN,X,Y,Site,SBIN,HBIN,Wafer,Voltage\nLSL,,,,,,,0\nUSL,,,,,,,10\nTest Num,,,,,,,101\n"
cross.write_text(columns + "001,1,1,1,5,5,W01,12\n001,1,1,2,1,1,W01,4\n002,2,2,1,1,1,W01,6\n", encoding="utf-8")
cross_args = ["--file", cross, "--ini", layout, "--site", "1", "--retest", "last"]
site_csv = folder / "site1.csv"
assert run("analyze", *cross_args)["summaries"][0]["mean"] == 6
assert run("export", *cross_args, "--output", site_csv)["records"] == 1
assert run("analyze", "--file", site_csv, "--ini", layout)["summaries"][0]["mean"] == 6
fails(1, "export", *cross_args, "--output", folder / "no-fail.xlsx")
first = run("export", *cross_args[:-1], "first", "--output", folder / "first-pass.xlsx")
assert (first["failChips"], first["retestGoodChips"]) == (0, 1)
assert run("export", "--file", cross, "--ini", layout, "--site", "2", "--retest", "retests",
           "--output", folder / "only-retests.csv")["records"] == 1
ft_sn = folder / "ft-sn.ini"
ft_sn.write_text(base_ini + "\n[RetestIdentity]\nTestMode=FT\n", encoding="utf-8")
cross.write_text(cross.read_text(encoding="utf-8").replace("W01,4", "W02,4"), encoding="utf-8")
assert run("export", "--file", cross, "--ini", ft_sn, "--wafer", "W01", "--retest", "last",
           "--output", folder / "ft-wafer.csv")["records"] == 1

constant = folder / "constant.csv"
constant.write_text(columns + "".join(f"{i},{i},1,1,1,1,W01,0.1\n" for i in range(10000)), encoding="utf-8")
summary = run("analyze", "--file", constant, "--ini", layout)["summaries"][0]
assert summary["mean"] == .1 and summary["sigma"] == 0 and summary["cpk"] is None
constant.write_text(columns.replace(",10\n", ",1e-15\n") + "1,1,1,1,1,1,W01,2e-16\n2,2,1,2,1,1,W01,4e-16\n", encoding="utf-8")
assert abs(run("analyze", "--file", constant, "--ini", layout)["summaries"][0]["cpk"] - 1) < 1e-12

uuid_ini = folder / "uuid.ini"
uuid_ini.write_text(base_ini + "\n[RetestIdentity]\nTestMode=FT\nUuidTestNumbers=999\n", encoding="utf-8")
warning = run("analyze", "--ini", uuid_ini, "--file", cross, "--file", constant)["warnings"]
assert any("5 / 5" in w and "999" in w and cross.name in w and constant.name in w for w in warning)
uuid_ini.write_text(base_ini + "\n[RetestIdentity]\nTestMode=FT\nUuidTestNumbers=101\n", encoding="utf-8")
file_ini = folder / "file.ini"
file_ini.write_text(base_ini + "\n[PredictionContext]\nMissingTokens=NOID\n", encoding="utf-8")
uuid_file = folder / "uuid.csv"
uuid_file.write_text("SN,X,Y,Site,SBIN,HBIN,Wafer,UUID,Voltage\nLSL,,,,,,,,0\nUSL,,,,,,,,10\nTest Num,,,,,,,101,102\n"
                     "A,1,1,1,5,5,W01,NOID,12\nB,2,2,2,1,1,W01,NOID,4\n", encoding="utf-8")
identity_catalog = folder / "identity.json"
identity_product = run("create-product", "--catalog", identity_catalog, "--name", "identity", "--ini", uuid_ini)
product = ["--catalog", identity_catalog, "--product", identity_product["id"]]
registration = ["register", *product, "--step", identity_product["steps"][0]["id"], "--lot", "L", "--wafer", "W02",
                "--file", uuid_file, "--ini", file_ini]
registered = run(*registration)["registrations"][0]
for _ in range(2):
    checked = run("analyze", *product, "--registration", registered["registrationId"], "--test", "102", "--by-wafer")
    assert checked["selectedRecords"] == 2 and checked["summaries"][0]["fails"] == 1 and checked["warnings"]
    assert checked["summaries"][0]["wafer"] == "W02" and checked["summaries"][0]["count"] == 2
partial = folder / "voltage-only.csv"
run("export", "--file", uuid_file, "--ini", uuid_ini, "--test", "102", "--retest", "all", "--output", partial)
strict = folder / "strict.ini"
strict.write_text(uuid_ini.read_text(encoding="utf-8") + "\n[PredictionContext]\nMissingTokens=NOID\n", encoding="utf-8")
reopened = run("analyze", "--file", partial, "--ini", strict)
assert reopened["selectedRecords"] == 2 and reopened["summaries"][0]["fails"] == 1 and reopened["warnings"]
good = run("yield", *product)
assert good["yields"][0]["missingIdentity"] == 2 and good["yields"][0]["total"] == 2
if sys.platform == "win32":
    import msvcrt
    with uuid_file.open("r+b") as locked:
        msvcrt.locking(locked.fileno(), msvcrt.LK_NBLCK, 1)
        failed = run("yield", *product, "--recalculate")
    assert not failed["current"] and failed["failedFiles"] == 1 and failed["usingPreviousResult"]
    assert failed["yields"] == good["yields"] and failed["calculatedUtc"] == good["calculatedUtc"]
    assert not run("yield", *product)["current"]
    assert run(*registration)["failedFiles"] == 0
    assert run("yield", *product)["current"]
print("PASS cross-site and FT export, UUID sentinels and warnings, stable Cpk, and retry after read failure")

rounds = folder / "rounds.csv"
rounds.write_text(columns + "A,1,1,1,1,1,W01,2\nA2,1,1, 1 ,5,5,W01,12\nA3,1,1,1,1,1,W01,3\n"
                  "B,2,2,2,5,5,W01,13\n,,,,,,,\n", encoding="utf-8")
args = ["--file", rounds, "--ini", layout]
hits = folder / "hits.json"
hits.write_text('{"ranges":[{"test":"101","minimum":11}]}', encoding="utf-8")
matched = run("analyze", *args, "--retest", "retests", "--filter", hits)
assert (matched["filteredRecords"], matched["selectedRecords"], matched["summaries"][0]["fails"]) == (3, 2, 1)
assert run("analyze", *args, "--site", "1", "--retest", "all")["summaries"][0]["count"] == 3
first_book = run("export", *args, "--retest", "first", "--output", folder / "first-only.xlsx")
with ZipFile(first_book["path"]) as saved:
    reference = cells(saved, 1)[7]
    # The blank serial causes display serials to be reassigned. Column H retains the source SN.
    assert first_book["failChips"] == 1 and first_book["referenceSerial"] == reference[4] == "1" and reference[7] == "A"
print("PASS earlier retest hit, padded Site, blank row exclusion and exported reference serial")

# The same CP chip can change Site and SN between temperatures. A missing test is not a Fail.
temp_catalog = folder / "温度目录.json"
temps = ["常温", "高温", "低温"]
def temperature_product(kind, uuid="", prefer=False):
    settings = dict(Name=kind, UuidTestNumbers=uuid, RetestMode=2, PreferGoodRetest=prefer)
    flow = [dict(Id=kind+str(i), Kind=kind, Name=n, Temperature=t) for i,(n,t) in enumerate(zip(temps,[25,125,-40]))]
    path = folder / (kind + "-flow.ini")
    path.write_text(base_ini + "\n[ManagedProduct]\nSettings=" + json.dumps(settings) + "\n[TestFlow]\n" +
                    "".join(f"Step{i+1}={json.dumps(s)}\n" for i,s in enumerate(flow)), encoding="utf-8")
    run("create-product", "--catalog", temp_catalog, "--ini", path)
    return ["--catalog",temp_catalog,"--product",kind]

cp = temperature_product("CP")
conditions = [*cp,"--kind","CP","--lot","L1","--wafer","W01"]
mapping = [
    [(1,5,15),(2,1,7),(3,1,8),(4,1,9),(5,1,10)],
    [(2,1,4),(1,5,13),(3,5,14),(4,1,2),(5,1,5)],
    [(1,5,12),(2,5,11),(4,"",6),(5,1,4)],
    [(1,1,3)]
]
for i,readings in enumerate(mapping):
    source = folder / f"cp-{i}.csv"
    source.write_text(columns.replace("Voltage",["Room","Hot","Cold"][i%3]) +
                      "".join(f"0{i}{x},{x},1,{i+1},{b},{b},W01,{v}\n" for x,b,v in readings),encoding="utf-8")
    run("register",*cp,"--file",source,"--lot","L1","--step",temps[i%3])
counts = run("temperature-groups",*conditions)
assert [s["name"] for s in counts["context"]["steps"]] == temps
assert {g["pattern"]:g["count"] for g in counts["groups"]} == dict(PFF=1,PPF=1,PFM=1,PPU=1,PPP=1),counts
chosen = ["export-temperature",*conditions,"--pattern","PFF","--pattern","PPF"]
for mode,expected in [("chips",2),("all",8),("step",2)]:
    book = folder / ("跨温 " + mode + ".xlsx")
    summary = run(*chosen,"--mode",mode,*(["--step","常温"] if mode=="step" else []),"--output",book)
    assert len(summary["sheets"])==expected and summary["chips"]==2,summary
    with ZipFile(book) as z:
        if mode != "step":
            assert [cells(z,n)[1][0] for n in [1,2]]==["PFF","PPF"]
            assert cells(z,1)[1][6:11]==["Pass","1","1","031","4"]
        else:
            assert [cells(z,n)[-1][-1] for n in [1,2]]==["3","7"]
            assert cells(z,1)[0][-1]=="Room"
        if mode=="all":
            assert [cells(z,n)[0][-1] for n in [3,5,7]]==["Room","Hot","Cold"]
            assert [cells(z,n)[-1][-1] for n in [3,5,7]]==["3","13","12"]
target_csv=folder / "常温-筛选.csv"
target=[*chosen,"--mode","step","--step","CP0","--output",target_csv]
assert run(*target)["records"]==2
assert run("analyze","--file",target_csv,"--ini",layout)["summaries"][0]["mean"]==5
fails(1,*target)
fails(1,*chosen,"--mode","step","--step","常温","--output",source,"--overwrite")
fails(2,*chosen,"--mode","step","--output",target_csv)
fails(1,*chosen,"--pattern","FFF","--mode","chips","--output",folder/"absent.xlsx")
assert run(*chosen,"--pattern","PFM","--mode","step","--step","低温","--output",folder/"cold.csv")["skippedUnmeasured"]==1
ft_args=temperature_product("FT","101",True)
for i in range(3):
    ft_path=folder/f"ft-{i}.csv"
    ft_path.write_text(columns.replace("Voltage","ID") +
        f"0{i},1,1,1,1,1,W{i},0001\n" + f"9{i},2,1,1,5,5,W{i},0001\n" +
        f"8{i},3,1,1,5,5,W{i},\n",encoding="utf-8")
    run("register",*ft_args,"--file",ft_path,"--lot","FT1","--step",temps[i])
ft_groups=run("temperature-groups",*ft_args,"--kind","FT")
assert ft_groups["groups"][0]["pattern"]=="PPP" and ft_groups["total"]==1 and ft_groups["context"]["missingIdentity"]==3
ft_result=folder/"ft-selection.xlsx"
run("export-temperature",*ft_args,"--kind","FT","--mode","step","--step","高温","--pattern","PPP","--output",ft_result)
with ZipFile(ft_result) as z:
    assert cells(z,1)[-1][6:10]==["01","0001","1","1"]
print("PASS CP & FT temperature groups, retest winners, all three export modes and reopenable single-step CSV")

product_ini = folder / "产品配置.ini"
run("export-product", *product_args, "--output", product_ini)
ini = product_ini.read_text(encoding="utf-8")
step = created["steps"][0]["id"]
edited = ini.replace('"Name":"常温"', '"Name":"室温"') + '\nStep2={"Id":"hot","Kind":"CP","Name":"高温","Temperature":85,"Required":true}\n'
product_ini.write_text(edited, encoding="utf-8")
updated = run("update-product", *product_args, "--name", "更新后的产品", "--ini", product_ini)
assert updated["product"]["id"] == created["id"] and updated["product"]["steps"][0]["id"] == step
assert updated["product"]["steps"][0]["name"] == "室温" and updated["product"]["steps"][1]["temperature"] == 85
before = catalog_path.read_bytes()
product_ini.write_text(edited.replace(f'"Id":"{step}"', '"Id":"renumbered"'), encoding="utf-8")
fails(1, "update-product", *product_args, "--ini", product_ini)
assert catalog_path.read_bytes() == before

manifest = folder / "批量来源.json"
second_archive = folder / "另一包.zip"
with ZipFile(second_archive, "w") as output:
    output.write(workbook, "sheets/data.xlsx")
inputs = [
    {"path": archive.name, "member": "a/first.csv", "step": step, "lot": "LOT-C", "ini": "layout.ini"},
    {"path": second_archive.name, "member": "sheets/data.xlsx", "sheet": "Hidden", "step": "hot", "lot": "LOT-C"},
    {"path": workbook.name, "sheet": "Measurements", "step": "hot", "lot": "LOT-D", "testTime": "2026-12-04"},
]
manifest.write_text(json.dumps(inputs), encoding="utf-8")
batch = run("register", *product_args, "--sources", manifest)["registrations"]
assert [row["worksheet"] for row in batch] == [None, "Hidden", "Measurements"]
assert not any(row["added"] for row in run("register", *product_args, "--sources", manifest)["registrations"])
before = catalog_path.read_bytes()
inputs[0]["lot"] = "ROLLBACK"
inputs[1]["member"] = "missing.xlsx"
manifest.write_text(json.dumps(inputs), encoding="utf-8")
fails(1, "register", *product_args, "--sources", manifest)
assert catalog_path.read_bytes() == before

relocated = folder / "首测迁移.csv"
relocated.write_bytes((folder / "常温 first.csv").read_bytes())
changed = run("edit-registration", *product_args, "--registration", ids[0], "--file", relocated,
    "--test-time", "2026-11-30", "--ini", folder / "layout.ini")
assert changed["registrationId"] == ids[0], changed
assert Path(changed["path"]).samefile(relocated), (changed["path"], relocated)
assert changed["testTime"].startswith("2026-11-30")
before = catalog_path.read_bytes()
fails(1, "edit-registration", *product_args, "--registration", ids[0], "--file", folder / "invalid.csv")
assert catalog_path.read_bytes() == before

specified = run("set-yield", *product_args, "--step", step, "--lot", "LOT-MANUAL", "--wafer", "W03",
    "--total", "100", "--good", "95")["registrationId"]
combined = run("set-yield", *product_args, "--combined", "CP", "--lot", "LOT-MANUAL", "--wafer", "W03", "--percent", "90.5")
run("set-yield", *product_args, "--registration", combined["registrationId"], "--percent", "91.5")
rows = [row for row in run("yield", *product_args)["yields"] if row["lot"] == "LOT-MANUAL"]
assert any(row["total"] == 100 and row["good"] == 95 and row["failed"] == 5 and row["yieldPercent"] == 95 for row in rows), rows
assert any(row["isCombined"] and row["total"] is None and row["yieldPercent"] == 91.5 for row in rows), rows
fails(2, "remove-registration", *product_args, "--registration", ids[0])
run("remove-registration", *product_args, "--registration", ids[0], "--registration", specified, "--confirm")
assert relocated.is_file() and run("yield", *product_args)["current"]
remaining = run("files", *product_args)["files"]
assert ids[0] not in [file["registrationId"] for file in remaining] and remaining[0]["registrationId"] == ids[1]
fails(2, "delete-product", *product_args)
run("delete-product", *product_args, "--confirm")
assert run("products", "--catalog", catalog_path)["products"] == [] and second_archive.is_file()
print("PASS CLI combined filters, reopenable CSV, fail XLSX, product INI, batch sources, relocation, specified yield, and safe removal")
PY
