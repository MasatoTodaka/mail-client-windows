-- unicode61 treats a run of Japanese as one word, of which only the beginning can be found. trigram
-- finds any part of the text (of three characters or more; FtsSearchIndex handles shorter ones).
-- It also gets the body, which replaces the snippet; NULL = downloaded but not indexed yet.
DROP TRIGGER messages_fts_ai;
DROP TRIGGER messages_fts_ad;
DROP TRIGGER messages_fts_au;
DROP TABLE messages_fts;

CREATE VIRTUAL TABLE messages_fts USING fts5(
    subject,
    from_display,
    from_address,
    body,
    tokenize = 'trigram'
);

INSERT INTO messages_fts(rowid, subject, from_display, from_address)
SELECT rowid, subject, from_display, from_address FROM messages;

CREATE TRIGGER messages_fts_ai AFTER INSERT ON messages BEGIN
    INSERT INTO messages_fts(rowid, subject, from_display, from_address)
    VALUES (new.rowid, new.subject, new.from_display, new.from_address);
END;

CREATE TRIGGER messages_fts_ad AFTER DELETE ON messages BEGIN
    DELETE FROM messages_fts WHERE rowid = old.rowid;
END;

-- Only for real changes: an update rewrites the index of the whole row, body included, and
-- messages are saved far more often than their subject changes.
CREATE TRIGGER messages_fts_au AFTER UPDATE OF subject, from_display, from_address ON messages
WHEN new.subject <> old.subject OR new.from_display <> old.from_display OR new.from_address <> old.from_address
BEGIN
    UPDATE messages_fts SET
        subject = new.subject,
        from_display = new.from_display,
        from_address = new.from_address
    WHERE rowid = old.rowid;
END;
