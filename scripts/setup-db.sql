-- HermesOrchestrator Database Setup Script
-- Run against SQL Server to initialize the database

-- Create database
IF NOT EXISTS (SELECT name FROM sys.databases WHERE name = 'HermesOrchestrator')
BEGIN
    CREATE DATABASE HermesOrchestrator;
    PRINT 'Database HermesOrchestrator created.';
END
GO

USE HermesOrchestrator;
GO

-- Create schema version tracking
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = '__SchemaVersion')
BEGIN
    CREATE TABLE __SchemaVersion (
        Version INT NOT NULL,
        AppliedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
        Description NVARCHAR(500)
    );
    INSERT INTO __SchemaVersion (Version, Description) VALUES (1, 'Initial schema');
    PRINT 'Schema version tracking created.';
END
GO

-- Create login and user for the application (adjust password)
IF NOT EXISTS (SELECT * FROM sys.server_principals WHERE name = 'hermes_app')
BEGIN
    CREATE LOGIN hermes_app WITH PASSWORD = 'ChangeMe!2026';
    PRINT 'Login hermes_app created.';
END
GO

IF NOT EXISTS (SELECT * FROM sys.database_principals WHERE name = 'hermes_app')
BEGIN
    CREATE USER hermes_app FOR LOGIN hermes_app;
    ALTER ROLE db_datareader ADD MEMBER hermes_app;
    ALTER ROLE db_datawriter ADD MEMBER hermes_app;
    PRINT 'User hermes_app created and permissions granted.';
END
GO

-- Enable Query Store for performance monitoring
ALTER DATABASE HermesOrchestrator
SET QUERY_STORE = ON
    (OPERATION_MODE = READ_WRITE,
     CLEANUP_POLICY = (STALE_QUERY_THRESHOLD_DAYS = 30),
     DATA_FLUSH_INTERVAL_SECONDS = 900,
     MAX_STORAGE_SIZE_MB = 1024,
     INTERVAL_LENGTH_MINUTES = 60);
GO

PRINT 'Database setup complete.';
GO