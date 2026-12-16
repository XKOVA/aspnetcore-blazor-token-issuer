SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @lock int;
EXEC @lock = sys.sp_getapplock @Resource = N'issuer/migration/002', @LockMode = 'Exclusive',
    @LockOwner = 'Transaction', @LockTimeout = 10000;
IF @lock < 0 THROW 51000, 'Migration lock unavailable.', 1;
IF OBJECT_ID(N'dbo.issuer_events_v1',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.issuer_events_v1 (
        locator binary(32) PRIMARY KEY,
        hint varbinary(max) NOT NULL,
        observed bit NOT NULL DEFAULT 0,
        attempts tinyint NOT NULL DEFAULT 0 CHECK (attempts <= 5),
        due datetime2(7) NULL DEFAULT SYSUTCDATETIME(),
        retain_until datetime2(7) NOT NULL DEFAULT DATEADD(day,30,SYSUTCDATETIME())
    );
    CREATE INDEX issuer_event_due ON dbo.issuer_events_v1 (due) WHERE due IS NOT NULL;
    CREATE TABLE dbo.issuer_receipts_v1 (
        locator binary(32) PRIMARY KEY,
        event_id binary(32) NOT NULL,
        original varbinary(max) NOT NULL,
        retain_until datetime2(7) NOT NULL DEFAULT DATEADD(day,7,SYSUTCDATETIME())
    );
    CREATE INDEX issuer_receipt_event ON dbo.issuer_receipts_v1 (event_id);
    CREATE TABLE dbo.issuer_observations_v1 (
        locator binary(32) PRIMARY KEY,
        payload varbinary(max) NOT NULL,
        retain_until datetime2(7) NOT NULL
    );
END;
COMMIT TRANSACTION;
