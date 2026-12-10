-- Standalone production rows never own or advance the shared sample draft revision.
DROP TRIGGER PrnMember_Freeze;
DROP TRIGGER PrnMember_OnlyInsertDraft;
CREATE TABLE PrnJob_New (
    JobId TEXT PRIMARY KEY NOT NULL,
    RequestId TEXT NOT NULL UNIQUE,
    DraftRevision INTEGER UNIQUE CHECK (DraftRevision IS NOT NULL OR Mode='ProductionRow'),
    Mode TEXT NOT NULL CHECK (Mode IN ('Sample', 'ProductionRow')),
    PresetName TEXT NOT NULL,
    WidthMm REAL NOT NULL CHECK (WidthMm > 0),
    GapMm REAL NOT NULL CHECK (GapMm >= 0),
    DriverProfile TEXT,
    Status TEXT NOT NULL DEFAULT 'LayoutPending'
        CHECK (Status IN ('LayoutPending', 'LayoutRecorded', 'NeedsReview', 'Exported'))
);
INSERT INTO PrnJob_New(rowid,JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile,Status)
SELECT rowid,JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile,Status FROM PrnJob;
DROP TABLE PrnJob;
ALTER TABLE PrnJob_New RENAME TO PrnJob;
CREATE TRIGGER PrnJob_Freeze BEFORE UPDATE OF JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile ON PrnJob
BEGIN SELECT RAISE(ABORT, 'PRN job inputs and preset are immutable'); END;
-- The deferred FK permits binding the standalone member before its header in one transaction.
-- Once the header exists its member list cannot grow, be rewritten or be removed.
CREATE TRIGGER PrnMember_OnlyBeforeHeader BEFORE INSERT ON PrnMember
WHEN EXISTS (SELECT 1 FROM PrnJob WHERE JobId=NEW.JobId)
BEGIN SELECT RAISE(ABORT,'PRN job already frozen'); END;
CREATE TRIGGER PrnMember_Freeze BEFORE UPDATE ON PrnMember
WHEN OLD.JobId IS NOT NULL OR EXISTS (SELECT 1 FROM PrnJob WHERE JobId=NEW.JobId)
BEGIN SELECT RAISE(ABORT,'PRN job members are immutable'); END;
ALTER TABLE PrnExportAttempt ADD COLUMN FailureReason TEXT
    CHECK (FailureReason IS NULL OR (Outcome='Failed' AND FailureReason='WorkstationUnavailable'));
CREATE INDEX IX_PrnMember_SessionJob ON PrnMember(SessionId,JobId) WHERE JobId IS NOT NULL;
