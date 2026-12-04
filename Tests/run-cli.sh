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
import json
import struct
import subprocess
import sys
from zipfile import ZipFile

folder = Path(sys.argv[1])
app = sys.argv[2]

def result(name):
    response = json.loads((folder / f"{name}.json").read_text(encoding="utf-8"))
    assert response["ok"], response
    return response["result"]

def run(*args):
    process = subprocess.run([app, *map(str, args)], capture_output=True, check=True, text=True, encoding="utf-8")
    response = json.loads(process.stdout)
    assert response["ok"], response
    return response["result"]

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
        cells = [f'<row r="{i}">' + ''.join(f'<c r="{chr(65 + j)}{i}" t="inlineStr"><is><t>{v}</t></is></c>'
                for j, v in enumerate(row) if v) + '</row>' for i, row in enumerate(rows, 1)]
        output.writestr(f"xl/worksheets/{member}.xml", f'<worksheet xmlns="{ns}"><sheetData>' + ''.join(cells) + '</sheetData></worksheet>')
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
PY
