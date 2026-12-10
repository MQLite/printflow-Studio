"""Read-only cross-check of the four SCRUM-11295 QA publications. Pass the QA directory."""
import hashlib
import json
import sqlite3
import struct
import sys
from contextlib import closing
from decimal import Decimal
from pathlib import Path


def check(condition, detail):
    if not condition:
        raise ValueError(detail)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()


def verify(root, case, count):
    path = root / "published" / (case + ".prn")
    workspace = root / case / "workspace" if case.startswith("row") else root / "samples"
    with closing(sqlite3.connect((workspace / "test.db").as_uri() + "?mode=ro", uri=True)) as db:
        db.row_factory = sqlite3.Row
        job, = db.execute("""
            SELECT j.JobId,j.RequestId,j.Status,p.AttemptId,p.Sha256,p.ByteLength,p.StagingPath,p.FileIdentity,
                   a.FinalLength,a.FinalSha256,a.FinalPath,p.Closed FROM PrnJob j JOIN PrnPublication p USING(JobId)
            JOIN PrnExportAttempt a ON a.AttemptId=p.AttemptId AND a.JobId=p.JobId
            WHERE p.TargetPath=? AND a.Outcome='Exported'""", (str(path),)).fetchall()
        job_id = job["JobId"]
        check(job["Status"] == "Exported" and job["Closed"] == 1 and Path(job["FinalPath"]) == path, "job state")
        check(db.execute("SELECT COUNT(*) FROM PrnExportAttempt WHERE JobId=? AND Outcome='Exported'",
                         (job_id,)).fetchone()[0] == 1, "successful attempts")
        members = list(db.execute("SELECT * FROM PrnMember WHERE JobId=?", (job_id,)))
        placements = list(db.execute("SELECT * FROM PrnPlacement WHERE JobId=? ORDER BY rowid", (job_id,)))
    stage = Path(job["StagingPath"])
    check(not stage.exists(), "successful stage still present")
    rip = json.loads((stage.parent.parent / "rip.json").read_text(encoding="utf-8-sig"))
    layout = rip["Layout"]
    actual = {(o["ReviewId"]["Value"], o["CopyNumber"]): o for o in layout["Objects"]}
    check(sum(m["Copies"] for m in members) == len(placements) == len(actual) == len(layout["Objects"]) == count, "count")
    check(layout["JobId"] == job_id and Path(layout["DocumentPath"]).name == rip["CompletedRip"]["DocumentName"]
          and rip["CompletedRip"]["Page"] == 1, "RIP document")
    settings = rip["Settings"]
    check(rip["OutputRoute"] == "FILE" and settings == dict(Device="HS 3200 DTF", DriverPort="LPT1:",
          Resolution="V720x2400 8 Pass", Media="V720x2400_DTF_8pass", WhiteInk="W1 spot",
          Mirrored=True, ScalePercent=100, Copies=1), "file-only settings")
    for m in members:
        src = workspace / m["RelativePath"]
        check(digest(src) == m["Sha256"] and src.stat().st_size == m["ByteLength"], str(src))
    for p in placements:
        o = actual[(p["ReviewId"], p["CopyNumber"])]
        rotated = p["RotationDegrees"] == 90
        check(p["RotationDegrees"] == o["RotationDegrees"], "rotation")
        expected = (p["XMm"], p["YMm"] + (p["HeightMm"] if rotated else 0),
                    p["HeightMm"] if rotated else p["WidthMm"], p["WidthMm"] if rotated else p["HeightMm"])
        observed = tuple(o[key] for key in ("XMm", "YMm", "PanelWidthMm", "PanelHeightMm"))
        check(all(abs(a - b) < 0.000101 for a, b in zip(expected, observed)), "panel readback")
    with path.open("rb") as stream:
        header = struct.unpack("<12I", stream.read(48))
    cols = int(Decimal(str(layout["PageWidthMm"])) * 720 / Decimal("25.4"))
    rows = int(Decimal(str(layout["PageHeightMm"])) * 2400 / Decimal("25.4"))
    stride = 4 * ((cols + 15) // 16)
    check(header[:6] == (0x74667966, 720, 2400, stride, rows, cols) and header[7:] == (5, 2, 8, 1, 0), "raster header")
    length, sha = path.stat().st_size, digest(path)
    check(length == 48 + rows * stride * 5 == job["ByteLength"] == job["FinalLength"] == rip["StagedFile"]["ByteLength"], "length")
    check(sha == job["Sha256"] == job["FinalSha256"] == rip["StagedFile"]["Sha256"]["Value"], "digest")
    identity = json.loads(job["FileIdentity"])
    check(identity == rip["StagedIdentity"], "RIP and publish-intent file identities")
    return dict(case=case, job=job_id, request=job["RequestId"], attempt=job["AttemptId"], copies=count,
                pageMm=[layout["PageWidthMm"], layout["PageHeightMm"]], raster=[cols, rows], bytes=length, sha256=sha)


if __name__ == "__main__":
    root = Path(sys.argv[1]).resolve(strict=True)
    cases = {"abc": 3, "edges": 2, "row4": 4, "row5": 5}
    check({p.stem for p in (root / "published").glob("*.prn")} == set(cases), "unexpected or missing formal output")
    print(json.dumps([verify(root, k, n) for k, n in cases.items()], indent=2))
