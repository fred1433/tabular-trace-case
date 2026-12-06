-- The Analysis Services service account reads the source database (processing impersonates it).
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'{{AS_ACCOUNT}}')
    CREATE LOGIN [{{AS_ACCOUNT}}] FROM WINDOWS;
GO
USE [{{SQLDB}}];
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'{{AS_ACCOUNT}}')
    CREATE USER [{{AS_ACCOUNT}}] FOR LOGIN [{{AS_ACCOUNT}}];
ALTER ROLE db_datareader ADD MEMBER [{{AS_ACCOUNT}}];
