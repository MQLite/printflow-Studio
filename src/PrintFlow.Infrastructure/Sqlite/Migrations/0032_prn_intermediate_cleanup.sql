ALTER TABLE PrnPublication ADD COLUMN CleanupPending INTEGER NOT NULL DEFAULT 0
    CHECK (CleanupPending IN (0,1));

-- Completed legacy attempts have the same job-owned input names and frozen member hashes.
UPDATE PrnPublication SET CleanupPending=1 WHERE Closed=1 AND AttemptId IN (
    SELECT AttemptId FROM PrnExportAttempt WHERE Outcome IN ('Exported','Failed','Cancelled')
);
CREATE INDEX IX_PrnPublication_Cleanup ON PrnPublication(JobId) WHERE CleanupPending=1;
