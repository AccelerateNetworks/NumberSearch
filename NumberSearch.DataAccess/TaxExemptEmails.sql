-- Customers whose orders are never charged sales tax, matched by the order's email address, see Models/TaxExemptEmail.cs.
-- Run this against the PostgresqlProd database with psql before deploying. Safe to run again.

-- Stop at the first failed statement, however this file is run.
\set ON_ERROR_STOP on

CREATE TABLE IF NOT EXISTS public."TaxExemptEmails"
(
    -- Stored and matched lower case and trimmed, so Someone@ and someone@ are the same customer.
    "Email" text NOT NULL PRIMARY KEY CHECK ("Email" = lower(btrim("Email")) AND "Email" <> ''),
    -- Put on the invoice as the tax name "Tax Exempt - <Reason>", for example 'Reseller permit on file' or 'Not required'.
    "Reason" text NOT NULL DEFAULT 'Reseller permit on file',
    "Notes" text NOT NULL DEFAULT '',
    "DateAdded" timestamp without time zone NOT NULL DEFAULT now()
);

ALTER TABLE public."TaxExemptEmails" OWNER TO "numberSearch";

-- Add a customer:
-- INSERT INTO public."TaxExemptEmails" ("Email", "Reason") VALUES (lower(btrim('someone@example.com')), 'Reseller permit on file') ON CONFLICT ("Email") DO UPDATE SET "Reason" = EXCLUDED."Reason";
