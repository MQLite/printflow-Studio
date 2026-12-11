-- Preserve the review/member foreign keys on existing jobs. External TIFF jobs keep
-- their confirmed layout, input evidence and destination together in an immutable payload.
DROP TRIGGER PrnMember_OnlyBeforeHeader;
DROP TRIGGER PrnMember_Freeze;
CREATE TABLE PrnJob_New (
    JobId TEXT PRIMARY KEY NOT NULL,
    RequestId TEXT NOT NULL UNIQUE,
    DraftRevision INTEGER UNIQUE CHECK (DraftRevision IS NOT NULL OR Mode IN ('ProductionRow','ExternalTiff')),
    Mode TEXT NOT NULL CHECK (Mode IN ('Sample','ProductionRow','ExternalTiff')),
    PresetName TEXT NOT NULL,
    WidthMm REAL NOT NULL CHECK (WidthMm > 0),
    GapMm REAL NOT NULL CHECK (GapMm >= 0),
    DriverProfile TEXT,
    Status TEXT NOT NULL DEFAULT 'LayoutPending'
        CHECK (Status IN ('LayoutPending','LayoutRecorded','NeedsReview','Exported')),
    CenterRows INTEGER NOT NULL DEFAULT 0 CHECK (CenterRows IN (0,1)),
    ExternalRequest TEXT,
    CHECK ((Mode = 'ExternalTiff' AND DraftRevision IS NULL AND Status <> 'LayoutPending'
            AND ExternalRequest IS NOT NULL AND json_valid(ExternalRequest))
        OR (Mode <> 'ExternalTiff' AND ExternalRequest IS NULL))
);
INSERT INTO PrnJob_New(rowid,JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile,Status,CenterRows)
SELECT rowid,JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile,Status,CenterRows FROM PrnJob;
DROP TABLE PrnJob;
ALTER TABLE PrnJob_New RENAME TO PrnJob;
CREATE TRIGGER PrnJob_Freeze BEFORE UPDATE OF JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile,CenterRows,ExternalRequest ON PrnJob
BEGIN SELECT RAISE(ABORT,'PRN job inputs, preset and destination are immutable'); END;
CREATE TRIGGER PrnMember_OnlyBeforeHeader BEFORE INSERT ON PrnMember
WHEN EXISTS (SELECT 1 FROM PrnJob WHERE JobId=NEW.JobId)
BEGIN SELECT RAISE(ABORT,'PRN job already frozen'); END;
CREATE TRIGGER PrnMember_Freeze BEFORE UPDATE ON PrnMember
WHEN OLD.JobId IS NOT NULL OR EXISTS (SELECT 1 FROM PrnJob WHERE JobId=NEW.JobId)
BEGIN SELECT RAISE(ABORT,'PRN job members are immutable'); END;
CREATE TRIGGER PrnJob_ExternalHasNoMembers BEFORE INSERT ON PrnJob
WHEN NEW.Mode='ExternalTiff' AND EXISTS (SELECT 1 FROM PrnMember WHERE JobId=NEW.JobId)
BEGIN SELECT RAISE(ABORT,'External PRN jobs cannot contain reviewed members'); END;
