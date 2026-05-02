-- 04_stored_procs_reset.sql
--Two stored procedures:
--    usp_SoftResetBacktests — deletes ALL backtest data (keeps live data and tickers)
--    usp_HardReset — deletes EVERYTHING from operational tables; reseeds identities
--    Idempotent — uses CREATE OR ALTER.

USE QualMaggie;
GO

CREATE OR ALTER PROCEDURE dbo.usp_SoftResetBacktests
AS
BEGIN
    SET NOCOUNT ON;

    BEGIN TRANSACTION;

    BEGIN TRY
        -- Delete in FK-respecting order
        DELETE FROM dbo.Trades              WHERE BacktestRunID IS NOT NULL;
        DELETE FROM dbo.OpenPositions       WHERE BacktestRunID IS NOT NULL;
        DELETE FROM dbo.Blacklist           WHERE BacktestRunID IS NOT NULL;
        DELETE FROM dbo.PortfolioSnapshot   WHERE BacktestRunID IS NOT NULL;
        DELETE FROM dbo.PerformanceReport   WHERE BacktestRunID IS NOT NULL;
        DELETE FROM dbo.BacktestRuns;

        COMMIT TRANSACTION;
        PRINT 'Soft reset complete: all backtest data removed.';
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        DECLARE @msg NVARCHAR(2000) = ERROR_MESSAGE();
        THROW 50001, @msg, 1;
    END CATCH
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_HardReset
AS
BEGIN
    SET NOCOUNT ON;

    BEGIN TRANSACTION;

    BEGIN TRY
        -- Wipe operational tables in FK-respecting order
        DELETE FROM dbo.Trades;
        DELETE FROM dbo.OpenPositions;
        DELETE FROM dbo.Blacklist;
        DELETE FROM dbo.PortfolioSnapshot;
        DELETE FROM dbo.PerformanceReport;
        DELETE FROM dbo.BacktestRuns;
        DELETE FROM dbo.PriceData;
        DELETE FROM dbo.EarningsDates;
        DELETE FROM dbo.MacroEventDates;
        DELETE FROM dbo.Tickers;
        DELETE FROM dbo.ErrorLog;
        DELETE FROM dbo.SettingsChangeLog;

        -- Reseed identities to start at 1 again
        DBCC CHECKIDENT ('dbo.Trades', RESEED, 0);
        DBCC CHECKIDENT ('dbo.OpenPositions', RESEED, 0);
        DBCC CHECKIDENT ('dbo.Blacklist', RESEED, 0);
        DBCC CHECKIDENT ('dbo.PortfolioSnapshot', RESEED, 0);
        DBCC CHECKIDENT ('dbo.PerformanceReport', RESEED, 0);
        DBCC CHECKIDENT ('dbo.BacktestRuns', RESEED, 0);
        DBCC CHECKIDENT ('dbo.PriceData', RESEED, 0);
        DBCC CHECKIDENT ('dbo.EarningsDates', RESEED, 0);
        DBCC CHECKIDENT ('dbo.MacroEventDates', RESEED, 0);
        DBCC CHECKIDENT ('dbo.Tickers', RESEED, 0);
        DBCC CHECKIDENT ('dbo.ErrorLog', RESEED, 0);
        DBCC CHECKIDENT ('dbo.SettingsChangeLog', RESEED, 0);

    COMMIT TRANSACTION;
    PRINT 'Hard reset complete: all operational data removed and identities reseeded.';
	END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0
            ROLLBACK TRANSACTION;

        DECLARE @msg NVARCHAR(2000) = ERROR_MESSAGE();
        THROW 50002, @msg, 1;
    END CATCH
END
GO
