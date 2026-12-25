-- Staff side of the Search page leads (https://ops.acceleratenetworks.com/Leads): status, notes, trust, private links
-- and number requests. See Models/SearchLeadDesk.cs.
-- Run this against the PostgresqlProd database with psql before deploying. Safe to run again, and safe while the
-- previous version is running: it only adds columns with defaults and one new table.

-- Stop at the first failed statement, however this file is run.
\set ON_ERROR_STOP on

BEGIN;

-- Give up instead of making the website wait behind us for a lock.
SET LOCAL lock_timeout = '5s';

ALTER TABLE public."SearchLeads"
    ADD COLUMN IF NOT EXISTS "Status" text NOT NULL DEFAULT 'New',
    ADD COLUMN IF NOT EXISTS "StaffNotes" text NOT NULL DEFAULT '',
    ADD COLUMN IF NOT EXISTS "StatusUpdatedBy" text NOT NULL DEFAULT '',
    ADD COLUMN IF NOT EXISTS "DateStatusUpdated" timestamp without time zone NULL,
    ADD COLUMN IF NOT EXISTS "Trusted" boolean NOT NULL DEFAULT false,
    ADD COLUMN IF NOT EXISTS "TrustedBy" text NOT NULL DEFAULT '',
    ADD COLUMN IF NOT EXISTS "DateTrusted" timestamp without time zone NULL,
    ADD COLUMN IF NOT EXISTS "TrustRemovedBy" text NOT NULL DEFAULT '',
    ADD COLUMN IF NOT EXISTS "DateTrustRemoved" timestamp without time zone NULL,
    -- SHA-256 of the private link's token. The token itself is shown to staff once and never stored.
    ADD COLUMN IF NOT EXISTS "LinkTokenHash" text NOT NULL DEFAULT '',
    ADD COLUMN IF NOT EXISTS "LinkCreatedBy" text NOT NULL DEFAULT '',
    ADD COLUMN IF NOT EXISTS "DateLinkCreated" timestamp without time zone NULL,
    -- When support was emailed about this lead, so the same person isn't reported twice in a day.
    ADD COLUMN IF NOT EXISTS "DateNotified" timestamp without time zone NULL;

CREATE UNIQUE INDEX IF NOT EXISTS "SearchLeads_LinkTokenHash_idx" ON public."SearchLeads" ("LinkTokenHash") WHERE "LinkTokenHash" <> '';

-- Numbers a lead asked for that the checkout can't sell by itself: our own spares, and carriers we buy from by hand.
CREATE TABLE IF NOT EXISTS public."SearchLeadNumberRequests"
(
    "SearchLeadNumberRequestId" uuid NOT NULL DEFAULT gen_random_uuid(),
    "SearchLeadId" uuid NOT NULL,
    "DialedNumber" character varying(10) NOT NULL,
    "IngestedFrom" text NOT NULL DEFAULT '',
    -- One of our own unassigned numbers. While the request is open nobody else can see or request it.
    "Spare" boolean NOT NULL DEFAULT false,
    "DateRequested" timestamp without time zone NOT NULL DEFAULT now(),
    "DateClosed" timestamp without time zone NULL,
    "ClosedBy" text NOT NULL DEFAULT '',
    CONSTRAINT "SearchLeadNumberRequests_pkey" PRIMARY KEY ("SearchLeadNumberRequestId"),
    CONSTRAINT "SearchLeadNumberRequests_SearchLeadId_fkey" FOREIGN KEY ("SearchLeadId")
        REFERENCES public."SearchLeads" ("SearchLeadId") ON DELETE CASCADE
);

ALTER TABLE public."SearchLeadNumberRequests" OWNER TO "numberSearch";

CREATE UNIQUE INDEX IF NOT EXISTS "SearchLeadNumberRequests_OpenSpare_idx" ON public."SearchLeadNumberRequests" ("DialedNumber") WHERE "Spare" AND "DateClosed" IS NULL;
CREATE UNIQUE INDEX IF NOT EXISTS "SearchLeadNumberRequests_OpenLead_idx" ON public."SearchLeadNumberRequests" ("SearchLeadId", "DialedNumber") WHERE "DateClosed" IS NULL;

COMMIT;
