-- QualMaggie Momentum Swing Trading System
-- sql/05_backup_setup.sql - Database backup stored procedures.

-- Per spec §17.2 – “A backup you’ve never restored is not a backup; it’s a hope.”
-- Three-tier strategy: daily full + 6-hour differential. Skip log backups
-- unless you switch the recovery model to FULL.

USAGE
-----
1. Create the backup folder FIRST (PowerShell admin):
   New-Item -Path 'C:\SqlBackups\QualMaggie' -ItemType Directory -Force
2. Run this script in master.
3. Schedule via SQL Server Agent or Windows Task Scheduler:
   Full daily at 2:00 AM: EXEC dbo.usp_BackupQualMaggie_Full
   Diff every 6 hours: EXEC dbo.usp_BackupQualMaggie_Diff
4. Quarterly: Test the restore. See docs/RUNBOOK.md.

Adjust the @path string for your environment if backups live elsewhere.

USE master;
GO

-- Full backup
CREATE OR ALTER PROCEDURE dbo.usp_BackupQualMaggie_Full
AS
BEGIN
    DECLARE @path NVARCHAR(500) =
        N'C:\SqlBackups\QualMaggie\QualMaggie_Full_' +
        CONVERT(NVARCHAR(20), GETDATE(), 112) + N'_' +
        REPLACE(CONVERT(NVARCHAR(20), GETDATE(), 108), N':', N'') + N'.bak';

    BACKUP DATABASE QualMaggie
    TO DISK = @path
    WITH COMPRESSION, CHECKSUM, INIT,
    NAME = N'QualMaggie Full Backup',
    DESCRIPTION = N'Daily full backup';

   -- Verify backup is readable before reporting success
    RESTORE VERIFYONLY FROM DISK = @path WITH CHECKSUM;

-- Delete backups older than 7 days (in-place rolling retention)
    EXEC master.sys.xp_delete_files
        N'C:\SqlBackups\QualMaggie\*.bak',
        7;
END;
GO

-- Differential backup
CREATE OR ALTER PROCEDURE dbo.usp_BackupQualMaggie_Diff
AS
BEGIN
    DECLARE @path NVARCHAR(500) =
        N'C:\SqlBackups\QualMaggie\QualMaggie_Diff_' +
        CONVERT(NVARCHAR(20), GETDATE(), 112) + N'_' +
        REPLACE(CONVERT(NVARCHAR(20), GETDATE(), 108), N':', N'') + N'.bak';

    BACKUP DATABASE QualMaggie
    TO DISK = @path
    WITH DIFFERENTIAL, COMPRESSION, CHECKSUM, INIT,
        NAME = N'QualMaggie Differential Backup';
END;
GO

PRINT '--- Backup stored procedures created ---';
PRINT 'Next: schedule them. See docs/RUNBOOK.md for the cadence.';
GO
