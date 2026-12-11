-- Jobs submitted before centering must reproduce their original coordinates on retry.
ALTER TABLE PrnJob ADD COLUMN CenterRows INTEGER NOT NULL DEFAULT 0 CHECK (CenterRows IN (0,1));
CREATE TRIGGER PrnJob_FreezeAlignment BEFORE UPDATE OF CenterRows ON PrnJob
BEGIN SELECT RAISE(ABORT, 'PRN row alignment is immutable'); END;
