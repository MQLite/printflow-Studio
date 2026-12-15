ALTER TABLE ProcessingSession ADD COLUMN ArtworkCornersJson TEXT NULL;
ALTER TABLE ProcessingAttempt ADD COLUMN ArtworkCornersJson TEXT NULL;

CREATE TRIGGER ProcessingAttempt_ArtworkCorners_Immutable
BEFORE UPDATE OF ArtworkCornersJson ON ProcessingAttempt
WHEN NEW.ArtworkCornersJson IS NOT OLD.ArtworkCornersJson
BEGIN
    SELECT RAISE(ABORT, 'Attempt artwork corner settings are immutable');
END;
