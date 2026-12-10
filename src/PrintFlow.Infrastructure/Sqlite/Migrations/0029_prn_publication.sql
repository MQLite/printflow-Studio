-- An open row without file identity means RIP completion has not been proven.
CREATE TABLE PrnPublication (
    AttemptId TEXT PRIMARY KEY NOT NULL,
    JobId TEXT NOT NULL REFERENCES PrnJob(JobId),
    StagingPath TEXT NOT NULL UNIQUE,
    TargetPath TEXT NOT NULL,
    ByteLength INTEGER,
    Sha256 TEXT,
    FileIdentity TEXT,
    ReviewDetail TEXT,
    Closed INTEGER NOT NULL DEFAULT 0 CHECK (Closed IN (0,1)),
    CHECK ((ByteLength IS NULL AND Sha256 IS NULL AND FileIdentity IS NULL) OR
           (ByteLength IS NOT NULL AND ByteLength>0 AND Sha256 IS NOT NULL AND length(Sha256)=64 AND FileIdentity IS NOT NULL))
);
CREATE UNIQUE INDEX UX_PrnPublication_Open ON PrnPublication(JobId) WHERE Closed=0;
CREATE TRIGGER PrnPublication_Close AFTER INSERT ON PrnExportAttempt
BEGIN
    UPDATE PrnPublication SET Closed=1 WHERE AttemptId=NEW.AttemptId AND JobId=NEW.JobId;
END;
