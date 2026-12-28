-- 0 = password.
ALTER TABLE accounts ADD COLUMN sign_in INTEGER NOT NULL DEFAULT 0;
