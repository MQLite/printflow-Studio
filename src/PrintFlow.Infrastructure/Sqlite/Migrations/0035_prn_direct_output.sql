-- StagingPath is the actual driver path. With direct output, retries reuse the
-- final name, so only a live attempt needs exclusive use of that path.
DROP TRIGGER PrnPublication_Close;
CREATE TABLE PrnPublication_New (
    AttemptId TEXT PRIMARY KEY NOT NULL,
    JobId TEXT NOT NULL REFERENCES PrnJob(JobId),
    StagingPath TEXT NOT NULL,
    TargetPath TEXT NOT NULL,
    ByteLength INTEGER,
    Sha256 TEXT,
    FileIdentity TEXT,
    ReviewDetail TEXT,
    Closed INTEGER NOT NULL DEFAULT 0 CHECK (Closed IN (0,1)),
    CleanupPending INTEGER NOT NULL DEFAULT 0 CHECK (CleanupPending IN (0,1)),
    CHECK ((ByteLength IS NULL AND Sha256 IS NULL AND FileIdentity IS NULL) OR
           (ByteLength IS NOT NULL AND ByteLength>0 AND Sha256 IS NOT NULL AND length(Sha256)=64 AND FileIdentity IS NOT NULL))
);
INSERT INTO PrnPublication_New
SELECT AttemptId,JobId,StagingPath,TargetPath,ByteLength,Sha256,FileIdentity,ReviewDetail,Closed,CleanupPending
FROM PrnPublication ORDER BY rowid;
DROP TABLE PrnPublication;
ALTER TABLE PrnPublication_New RENAME TO PrnPublication;
CREATE UNIQUE INDEX UX_PrnPublication_Open ON PrnPublication(JobId) WHERE Closed=0;
CREATE UNIQUE INDEX UX_PrnPublication_Output ON PrnPublication(StagingPath COLLATE NOCASE) WHERE Closed=0;
CREATE INDEX IX_PrnPublication_Cleanup ON PrnPublication(JobId) WHERE CleanupPending=1;
CREATE TRIGGER PrnPublication_Close AFTER INSERT ON PrnExportAttempt
BEGIN
    UPDATE PrnPublication SET Closed=1 WHERE AttemptId=NEW.AttemptId AND JobId=NEW.JobId;
END;
