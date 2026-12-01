-- One workstation-wide draft. Each edit increments the revision checked by submission.
CREATE TABLE PrnDraft (
    Id INTEGER PRIMARY KEY CHECK (Id = 1),
    Revision INTEGER NOT NULL CHECK (Revision >= 0)
);
INSERT INTO PrnDraft VALUES (1, 0);

CREATE TABLE PrnJob (
    JobId TEXT PRIMARY KEY NOT NULL,
    RequestId TEXT NOT NULL UNIQUE,
    DraftRevision INTEGER NOT NULL UNIQUE,
    Mode TEXT NOT NULL CHECK (Mode IN ('Sample', 'ProductionRow')),
    PresetName TEXT NOT NULL,
    WidthMm REAL NOT NULL CHECK (WidthMm > 0),
    GapMm REAL NOT NULL CHECK (GapMm >= 0),
    DriverProfile TEXT,
    Status TEXT NOT NULL DEFAULT 'LayoutPending'
        CHECK (Status IN ('LayoutPending', 'LayoutRecorded', 'NeedsReview', 'Exported'))
);

-- Submission binds every draft member to its new job before inserting the job header.
-- The deferred FK allows that transaction order. An existing job cannot gain members.
CREATE TABLE PrnMember (
    MemberId INTEGER PRIMARY KEY,
    JobId TEXT REFERENCES PrnJob(JobId) DEFERRABLE INITIALLY DEFERRED,
    SessionId TEXT NOT NULL REFERENCES ProcessingSession(Id),
    PrintOutputId TEXT NOT NULL REFERENCES PrintOutput(Id),
    ReviewId TEXT NOT NULL REFERENCES ReviewDecision(Id),
    Sha256 TEXT NOT NULL CHECK (length(Sha256) = 64),
    ByteLength INTEGER NOT NULL CHECK (ByteLength > 0),
    RelativePath TEXT NOT NULL,
    WidthMm REAL NOT NULL CHECK (WidthMm > 0),
    HeightMm REAL NOT NULL CHECK (HeightMm > 0),
    Copies INTEGER NOT NULL CHECK (Copies BETWEEN 1 AND 2147483647),
    UNIQUE (JobId, ReviewId)
);
CREATE UNIQUE INDEX UX_PrnMember_Draft ON PrnMember(ReviewId) WHERE JobId IS NULL;
CREATE TRIGGER PrnMember_OnlyInsertDraft BEFORE INSERT ON PrnMember WHEN NEW.JobId IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'New PRN input must belong to the draft'); END;
CREATE TRIGGER PrnMember_Freeze BEFORE UPDATE ON PrnMember
WHEN OLD.JobId IS NOT NULL OR EXISTS (SELECT 1 FROM PrnJob WHERE JobId = NEW.JobId)
BEGIN SELECT RAISE(ABORT, 'PRN job members are immutable'); END;
CREATE TRIGGER PrnMember_Keep BEFORE DELETE ON PrnMember WHEN OLD.JobId IS NOT NULL
BEGIN SELECT RAISE(ABORT, 'PRN job members are retained'); END;
CREATE TRIGGER PrnJob_Freeze BEFORE UPDATE OF JobId,RequestId,DraftRevision,Mode,PresetName,WidthMm,GapMm,DriverProfile ON PrnJob
BEGIN SELECT RAISE(ABORT, 'PRN job inputs and preset are immutable'); END;

CREATE TABLE PrnPlacement (
    JobId TEXT NOT NULL,
    ReviewId TEXT NOT NULL,
    CopyNumber INTEGER NOT NULL CHECK (CopyNumber >= 1),
    XMm REAL NOT NULL CHECK (XMm >= 0),
    YMm REAL NOT NULL CHECK (YMm >= 0),
    WidthMm REAL NOT NULL CHECK (WidthMm > 0),
    HeightMm REAL NOT NULL CHECK (HeightMm > 0),
    RotationDegrees INTEGER NOT NULL CHECK (RotationDegrees IN (0, 90)),
    PRIMARY KEY (JobId, ReviewId, CopyNumber),
    FOREIGN KEY (JobId, ReviewId) REFERENCES PrnMember(JobId, ReviewId)
);

CREATE TABLE PrnExportAttempt (
    AttemptId TEXT PRIMARY KEY NOT NULL,
    JobId TEXT NOT NULL REFERENCES PrnJob(JobId),
    Outcome TEXT NOT NULL CHECK (Outcome IN ('Failed','Cancelled','NeedsReview','Exported')),
    StagingPath TEXT NOT NULL,
    FinalPath TEXT,
    FinalLength INTEGER,
    FinalSha256 TEXT,
    Detail TEXT,
    CHECK ((Outcome = 'Exported' AND FinalPath IS NOT NULL AND FinalLength IS NOT NULL
            AND FinalLength > 0 AND FinalSha256 IS NOT NULL AND length(FinalSha256) = 64)
        OR (Outcome <> 'Exported' AND FinalPath IS NULL AND FinalLength IS NULL AND FinalSha256 IS NULL))
);
CREATE INDEX IX_PrnExportAttempt_Job ON PrnExportAttempt(JobId);
CREATE UNIQUE INDEX UX_PrnExportAttempt_Exported ON PrnExportAttempt(JobId) WHERE Outcome = 'Exported';
