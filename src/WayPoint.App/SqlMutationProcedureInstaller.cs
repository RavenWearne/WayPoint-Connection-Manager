using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace WayPoint.App;

/// <summary>Installs database-owned entry points used to progressively remove operator table DML.</summary>
internal static class SqlMutationProcedureInstaller
{
    internal const string ValuesTypeName = "dbo.WayPointWriteValue";
    internal const string CreateProcedureName = "dbo.WayPointCreateConnection";
    internal const string UpdateProcedureName = "dbo.WayPointUpdateConnection";
    internal const string DeleteProcedureName = "dbo.WayPointDeleteConnection";
    internal const string DeleteBatchTypeName = "dbo.WayPointDeleteValue";
    internal const string DeleteBatchProcedureName = "dbo.WayPointDeleteConnections";
    internal const string MoveTypeName = "dbo.WayPointMoveChange";
    internal const string MoveProcedureName = "dbo.WayPointMoveConnections";
    internal const string RestoreProcedureName = "dbo.WayPointRestoreBatch";
    internal const string ArchiveSummaryProcedureName = "dbo.WayPointListRestorableArchives";

    internal static async Task EnsureArchiveSummaryProcedureAsync(SqlConnection connection, SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string definition = """
            CREATE OR ALTER PROCEDURE [dbo].[WayPointListRestorableArchives]
            AS
            BEGIN
                SET NOCOUNT ON;
                SELECT a.[ArchiveBatchId],MAX(a.[ArchivedAt]) AS [ArchivedAt],MAX(a.[Operation]) AS [Operation],COUNT_BIG(*) AS [ItemCount]
                FROM [dbo].[WayPointConnectionArchive] AS a
                WHERE NOT EXISTS
                (
                    SELECT 1 FROM [dbo].[WayPointConnectionAudit] AS r
                    WHERE r.[OperationId]=a.[ArchiveBatchId] AND r.[Operation]='RESTORE'
                )
                GROUP BY a.[ArchiveBatchId]
                ORDER BY MAX(a.[ArchivedAt]) DESC;
            END
            """;
        await ExecuteAsync(connection, transaction, definition, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task EnsureCreateProcedureAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> schemaColumns, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction,
            "IF TYPE_ID(N'dbo.WayPointWriteValue') IS NULL EXEC(N'CREATE TYPE [dbo].[WayPointWriteValue] AS TABLE ([FieldName] sysname NOT NULL PRIMARY KEY, [FieldValue] nvarchar(max) NULL, [IsNull] bit NOT NULL);');",
            cancellationToken).ConfigureAwait(false);

        var appColumns = SqlConnectionWriter.GetWriteFieldNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = schemaColumns.Where(column => appColumns.Contains(column.Name) &&
            !column.IsIdentity && !column.IsComputed && !column.Name.Equals("WayPointRowVersion", StringComparison.OrdinalIgnoreCase) &&
            !column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) &&
            !column.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var column in columns) _ = SqlType(column);
        if (!columns.Any(column => column.Name.Equals("ConstantID", StringComparison.OrdinalIgnoreCase)) ||
            !columns.Any(column => column.Name.Equals("Name", StringComparison.OrdinalIgnoreCase)) ||
            !columns.Any(column => column.Name.Equals("Type", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The connection table does not include the minimum columns required by the WayPoint create procedure.");

        string columnList = string.Join(",", columns.Select(column => $"[{Quote(column.Name)}]"));
        string selectList = string.Join(",", columns.Select(column => ValueExpression(column)));
        string allowedNames = string.Join(",", columns.Select(column => $"N'{Literal(column.Name)}'"));
        string conversionChecks = string.Join(Environment.NewLine, columns.Select(ConversionCheck));
        string definition = $"""
            CREATE OR ALTER PROCEDURE [dbo].[WayPointCreateConnection]
                @Values [dbo].[WayPointWriteValue] READONLY
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @StartedTransaction bit = 0;
                IF @@TRANCOUNT = 0 BEGIN BEGIN TRANSACTION; SET @StartedTransaction = 1; END;

                BEGIN TRY
                    DECLARE @LockResult int;
                    EXEC @LockResult = sys.sp_getapplock @Resource=N'WayPoint.SqlConnectionMutations', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=8000;
                    IF @LockResult < 0 THROW 51000, 'Another WayPoint user is changing the connection tree.', 1;
                    IF (SELECT COUNT_BIG(*) FROM @Values) <> {columns.Length} OR EXISTS (SELECT 1 FROM @Values WHERE [FieldName] NOT IN ({allowedNames}))
                        THROW 51001, 'The create request does not match the installed WayPoint field contract.', 1;
                    {conversionChecks}

                    DECLARE @ConnectionId uniqueidentifier = TRY_CONVERT(uniqueidentifier, (SELECT [FieldValue] FROM @Values WHERE [FieldName]=N'ConstantID'));
                    DECLARE @ParentId varchar(128) = (SELECT [FieldValue] FROM @Values WHERE [FieldName]=N'ParentID' AND [IsNull]=0);
                    IF @ConnectionId IS NULL THROW 51002, 'The connection ID is invalid.', 1;
                    IF @ParentId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@ParentId AND [Type]='Container')
                        THROW 51003, 'The destination folder no longer exists.', 1;
                    IF (SELECT COUNT_BIG(*) FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK)) >= 50000
                        THROW 51004, 'The connection tree is at its supported item limit.', 1;
                    IF @ParentId IS NOT NULL
                    BEGIN
                        DECLARE @ParentDepth int;
                        WITH [Ancestors] AS
                        (
                            SELECT [ConstantID],[ParentID],1 AS [Depth] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@ParentId
                            UNION ALL
                            SELECT parent.[ConstantID],parent.[ParentID],child.[Depth]+1 FROM [dbo].[tblCons] AS parent WITH (UPDLOCK,HOLDLOCK)
                            INNER JOIN [Ancestors] AS child ON child.[ParentID]=parent.[ConstantID] WHERE child.[Depth]<257
                        )
                        SELECT @ParentDepth=MAX([Depth]) FROM [Ancestors] OPTION (MAXRECURSION 258);
                        IF @ParentDepth >= 256 THROW 51005, 'The destination would exceed the supported connection tree depth.', 1;
                    END;

                    DECLARE @Created TABLE ([Version] binary(8) NOT NULL);
                    INSERT INTO [dbo].[tblCons] ({columnList})
                        OUTPUT INSERTED.[WayPointRowVersion] INTO @Created([Version])
                        SELECT {selectList};
                    IF @@ROWCOUNT <> 1 THROW 51006, 'The connection was not created exactly once.', 1;
                    INSERT INTO [dbo].[WayPointConnectionAudit]
                        ([OperationId],[Operation],[ConnectionId],[ParentId],[OccurredAt],[Actor],[BeforeVersion],[AfterVersion],[ItemCount])
                    SELECT NEWID(),'CREATE',@ConnectionId,TRY_CONVERT(uniqueidentifier,@ParentId),SYSUTCDATETIME(),
                        LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256),NULL,[Version],1 FROM @Created;
                    SELECT [Version] FROM @Created;
                    IF @StartedTransaction = 1 COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @StartedTransaction = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH;
            END
            """;
        await ExecuteAsync(connection, transaction, definition, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task EnsureUpdateProcedureAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> schemaColumns, CancellationToken cancellationToken)
    {
        var appColumns = SqlConnectionWriter.GetWriteFieldNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = schemaColumns.Where(column => appColumns.Contains(column.Name) &&
            !column.IsIdentity && !column.IsComputed && !column.Name.Equals("ConstantID", StringComparison.OrdinalIgnoreCase) &&
            !column.Name.Equals("ParentID", StringComparison.OrdinalIgnoreCase) &&
            !column.Name.Equals("PositionID", StringComparison.OrdinalIgnoreCase) &&
            !column.Name.Equals("LastChange", StringComparison.OrdinalIgnoreCase) &&
            !column.Name.Equals("Type", StringComparison.OrdinalIgnoreCase) &&
            !column.Name.Equals("WayPointRowVersion", StringComparison.OrdinalIgnoreCase) &&
            !column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) &&
            !column.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var column in columns) _ = SqlType(column);
        string allowedNames = string.Join(",", columns.Select(column => $"N'{Literal(column.Name)}'"));
        string setList = string.Join(",", columns.Select(column =>
        {
            string field = Literal(column.Name);
            return $"[{Quote(column.Name)}]=CASE WHEN EXISTS (SELECT 1 FROM @Values WHERE [FieldName]=N'{field}') THEN {ValueExpression(column)} ELSE [target].[{Quote(column.Name)}] END";
        }));
        string conversionChecks = string.Join(Environment.NewLine, columns.Select(ConversionCheck));
        string definition = $"""
            CREATE OR ALTER PROCEDURE [dbo].[WayPointUpdateConnection]
                @ConstantId varchar(128),
                @ExpectedVersion binary(8),
                @Values [dbo].[WayPointWriteValue] READONLY
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @StartedTransaction bit = 0;
                IF @@TRANCOUNT = 0 BEGIN BEGIN TRANSACTION; SET @StartedTransaction = 1; END;

                BEGIN TRY
                    DECLARE @LockResult int;
                    EXEC @LockResult = sys.sp_getapplock @Resource=N'WayPoint.SqlConnectionMutations', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=8000;
                    IF @LockResult < 0 THROW 51010, 'Another WayPoint user is changing the connection tree.', 1;
                    IF @ExpectedVersion IS NULL OR DATALENGTH(@ExpectedVersion) <> 8 THROW 51011, 'The expected SQL rowversion is invalid.', 1;
                    IF NOT EXISTS (SELECT 1 FROM @Values) OR EXISTS (SELECT 1 FROM @Values WHERE [FieldName] NOT IN ({allowedNames}))
                        THROW 51012, 'The update request contains no fields or an unsupported field.', 1;
                    {conversionChecks}

                    DECLARE @Updated TABLE ([BeforeVersion] binary(8) NOT NULL, [AfterVersion] binary(8) NOT NULL);
                    UPDATE [target]
                    SET {setList}, [LastChange]=SYSUTCDATETIME()
                    OUTPUT DELETED.[WayPointRowVersion], INSERTED.[WayPointRowVersion] INTO @Updated([BeforeVersion],[AfterVersion])
                    FROM [dbo].[tblCons] AS [target]
                    WHERE [target].[ConstantID]=@ConstantId AND [target].[WayPointRowVersion]=@ExpectedVersion;
                    IF @@ROWCOUNT <> 1 THROW 51013, 'The connection changed or disappeared before the update.', 1;
                    INSERT INTO [dbo].[WayPointConnectionAudit]
                        ([OperationId],[Operation],[ConnectionId],[ParentId],[OccurredAt],[Actor],[BeforeVersion],[AfterVersion],[ItemCount])
                    SELECT NEWID(),'UPDATE',TRY_CONVERT(uniqueidentifier,@ConstantId),NULL,SYSUTCDATETIME(),
                        LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256),[BeforeVersion],[AfterVersion],1 FROM @Updated;
                    SELECT [BeforeVersion],[AfterVersion] FROM @Updated;
                    IF @StartedTransaction = 1 COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @StartedTransaction = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH;
            END
            """;
        await ExecuteAsync(connection, transaction, definition, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task EnsureDeleteProcedureAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> schemaColumns, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction,
            "IF TYPE_ID(N'dbo.WayPointDeleteValue') IS NULL EXEC(N'CREATE TYPE [dbo].[WayPointDeleteValue] AS TABLE ([ConstantID] varchar(128) NOT NULL PRIMARY KEY, [ExpectedVersion] binary(8) NOT NULL);');",
            cancellationToken).ConfigureAwait(false);
        var archivedColumns = schemaColumns.Where(column => !column.IsIdentity &&
            !column.Name.Equals("WayPointRowVersion", StringComparison.OrdinalIgnoreCase) &&
            !column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) &&
            !column.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase)).ToArray();
        string columns = string.Join(",", archivedColumns.Select(column => $"[{Quote(column.Name)}]"));
        string sourceColumns = string.Join(",", archivedColumns.Select(column => $"c.[{Quote(column.Name)}]"));
        string definition = $"""
            CREATE OR ALTER PROCEDURE [dbo].[WayPointDeleteConnection]
                @ConstantId varchar(128),
                @ExpectedVersion binary(8),
                @ArchiveBatchId uniqueidentifier
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @StartedTransaction bit = 0;
                IF @@TRANCOUNT = 0 BEGIN BEGIN TRANSACTION; SET @StartedTransaction = 1; END;

                BEGIN TRY
                    DECLARE @LockResult int;
                    EXEC @LockResult = sys.sp_getapplock @Resource=N'WayPoint.SqlConnectionMutations', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=8000;
                    IF @LockResult < 0 THROW 51020, 'Another WayPoint user is changing the connection tree.', 1;
                    IF @ConstantId IS NULL OR @ExpectedVersion IS NULL OR @ArchiveBatchId IS NULL
                        THROW 51021, 'The connection delete request is incomplete.', 1;
                    DECLARE @BeforeVersion binary(8), @Parent varchar(128), @ConnectionId uniqueidentifier;
                    SELECT @BeforeVersion=[WayPointRowVersion], @Parent=[ParentID], @ConnectionId=TRY_CONVERT(uniqueidentifier,[ConstantID])
                    FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK)
                    WHERE [ConstantID]=@ConstantId AND [WayPointRowVersion]=@ExpectedVersion;
                    IF @BeforeVersion IS NULL THROW 51022, 'The connection changed or disappeared before deletion.', 1;
                    IF EXISTS (SELECT 1 FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ParentID]=@ConstantId)
                        THROW 51023, 'Delete child connections before deleting their parent folder.', 1;

                    INSERT INTO [dbo].[WayPointConnectionArchive] ({columns},[ArchiveBatchId],[ArchivedAt],[Operation],[Actor])
                    SELECT {columns},@ArchiveBatchId,SYSUTCDATETIME(),'DELETE',LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256)
                    FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK)
                    WHERE [ConstantID]=@ConstantId AND [WayPointRowVersion]=@ExpectedVersion;
                    IF @@ROWCOUNT <> 1 THROW 51024, 'The connection was not archived exactly once.', 1;

                    DELETE FROM [dbo].[tblCons] WHERE [ConstantID]=@ConstantId AND [WayPointRowVersion]=@ExpectedVersion;
                    IF @@ROWCOUNT <> 1 THROW 51025, 'The connection changed during deletion.', 1;
                    INSERT INTO [dbo].[WayPointConnectionAudit]
                        ([OperationId],[Operation],[ConnectionId],[ParentId],[OccurredAt],[Actor],[BeforeVersion],[AfterVersion],[ItemCount])
                    VALUES (@ArchiveBatchId,'DELETE',@ConnectionId,TRY_CONVERT(uniqueidentifier,@Parent),SYSUTCDATETIME(),
                        LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256),@BeforeVersion,NULL,1);
                    IF @StartedTransaction = 1 COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @StartedTransaction = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH;
            END
            """;
        await ExecuteAsync(connection, transaction, definition, cancellationToken).ConfigureAwait(false);

        string batchDefinition = $"""
            CREATE OR ALTER PROCEDURE [dbo].[WayPointDeleteConnections]
                @RootId varchar(128),
                @ArchiveBatchId uniqueidentifier,
                @Connections [dbo].[WayPointDeleteValue] READONLY
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @StartedTransaction bit = 0;
                IF @@TRANCOUNT = 0 BEGIN BEGIN TRANSACTION; SET @StartedTransaction = 1; END;

                BEGIN TRY
                    DECLARE @LockResult int;
                    EXEC @LockResult = sys.sp_getapplock @Resource=N'WayPoint.SqlConnectionMutations', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=8000;
                    IF @LockResult < 0 THROW 51020, 'Another WayPoint user is changing the connection tree.', 1;
                    DECLARE @InputCount bigint=(SELECT COUNT_BIG(*) FROM @Connections);
                    IF @RootId IS NULL OR @ArchiveBatchId IS NULL OR @InputCount<1 OR @InputCount>50000
                        THROW 51021, 'The subtree delete request is incomplete or exceeds its item limit.', 1;

                    DECLARE @Tree table
                    (
                        [ConstantID] varchar(128) NOT NULL PRIMARY KEY,
                        [ParentID] varchar(128) NULL,
                        [Version] binary(8) NOT NULL,
                        [ConnectionId] uniqueidentifier NULL,
                        [Depth] int NOT NULL
                    );
                    ;WITH [Subtree] AS
                    (
                        SELECT c.[ConstantID],c.[ParentID],c.[WayPointRowVersion],1 AS [Depth]
                        FROM [dbo].[tblCons] AS c WITH (UPDLOCK,HOLDLOCK)
                        WHERE c.[ConstantID]=@RootId
                        UNION ALL
                        SELECT child.[ConstantID],child.[ParentID],child.[WayPointRowVersion],parent.[Depth]+1
                        FROM [dbo].[tblCons] AS child WITH (UPDLOCK,HOLDLOCK)
                        INNER JOIN [Subtree] AS parent ON child.[ParentID]=parent.[ConstantID]
                        WHERE parent.[Depth]<256
                    )
                    INSERT INTO @Tree ([ConstantID],[ParentID],[Version],[ConnectionId],[Depth])
                    SELECT [ConstantID],[ParentID],[WayPointRowVersion],TRY_CONVERT(uniqueidentifier,[ConstantID]),[Depth]
                    FROM [Subtree] OPTION (MAXRECURSION 258);

                    DECLARE @TreeCount bigint=(SELECT COUNT_BIG(*) FROM @Tree);
                    IF @TreeCount<>@InputCount OR
                       EXISTS (SELECT 1 FROM @Tree AS t LEFT JOIN @Connections AS r ON r.[ConstantID]=t.[ConstantID]
                               WHERE r.[ConstantID] IS NULL OR r.[ExpectedVersion]<>t.[Version]) OR
                       EXISTS (SELECT 1 FROM @Connections AS r LEFT JOIN @Tree AS t ON t.[ConstantID]=r.[ConstantID]
                               WHERE t.[ConstantID] IS NULL)
                        THROW 51022, 'The selected subtree or one of its rowversions changed. Refresh before deleting.', 1;
                    IF EXISTS (SELECT 1 FROM @Tree AS parent INNER JOIN [dbo].[tblCons] AS child WITH (UPDLOCK,HOLDLOCK)
                               ON child.[ParentID]=parent.[ConstantID] WHERE parent.[Depth]=256)
                        THROW 51026, 'The selected subtree exceeds the supported hierarchy depth.', 1;

                    INSERT INTO [dbo].[WayPointConnectionArchive] ({columns},[ArchiveBatchId],[ArchivedAt],[Operation],[Actor])
                    SELECT {sourceColumns},@ArchiveBatchId,SYSUTCDATETIME(),'DELETE',LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256)
                    FROM [dbo].[tblCons] AS c WITH (UPDLOCK,HOLDLOCK)
                    INNER JOIN @Tree AS t ON t.[ConstantID]=c.[ConstantID] AND t.[Version]=c.[WayPointRowVersion];
                    IF @@ROWCOUNT<>@InputCount THROW 51024, 'The subtree was not archived completely.', 1;

                    DELETE c FROM [dbo].[tblCons] AS c
                    INNER JOIN @Tree AS t ON t.[ConstantID]=c.[ConstantID] AND t.[Version]=c.[WayPointRowVersion];
                    IF @@ROWCOUNT<>@InputCount THROW 51025, 'The subtree changed during deletion.', 1;

                    INSERT INTO [dbo].[WayPointConnectionAudit]
                        ([OperationId],[Operation],[ConnectionId],[ParentId],[OccurredAt],[Actor],[BeforeVersion],[AfterVersion],[ItemCount])
                    SELECT @ArchiveBatchId,'DELETE',t.[ConnectionId],TRY_CONVERT(uniqueidentifier,t.[ParentID]),SYSUTCDATETIME(),
                        LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256),t.[Version],NULL,1
                    FROM @Tree AS t;
                    IF @@ROWCOUNT<>@InputCount THROW 51027, 'The subtree audit was not written completely.', 1;
                    IF @StartedTransaction=1 COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @StartedTransaction=1 AND XACT_STATE()<>0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH;
            END
            """;
        await ExecuteAsync(connection, transaction, batchDefinition, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task EnsureMoveProcedureAsync(SqlConnection connection, SqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction,
            "IF TYPE_ID(N'dbo.WayPointMoveChange') IS NULL EXEC(N'CREATE TYPE [dbo].[WayPointMoveChange] AS TABLE ([ConstantID] varchar(128) NOT NULL PRIMARY KEY, [ParentID] varchar(128) NULL, [PositionID] int NOT NULL, [ExpectedVersion] binary(8) NOT NULL);');",
            cancellationToken).ConfigureAwait(false);
        const string definition = """
            CREATE OR ALTER PROCEDURE [dbo].[WayPointMoveConnections]
                @MovedId varchar(128),
                @DestinationId varchar(128) = NULL,
                @Changes [dbo].[WayPointMoveChange] READONLY
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @StartedTransaction bit = 0;
                IF @@TRANCOUNT = 0 BEGIN BEGIN TRANSACTION; SET @StartedTransaction = 1; END;

                BEGIN TRY
                    DECLARE @LockResult int;
                    EXEC @LockResult = sys.sp_getapplock @Resource=N'WayPoint.SqlConnectionMutations', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=8000;
                    IF @LockResult < 0 THROW 51030, 'Another WayPoint user is changing the connection tree.', 1;
                    DECLARE @ChangeCount int = (SELECT COUNT(*) FROM @Changes);
                    IF @MovedId IS NULL OR @ChangeCount < 1 OR @ChangeCount > 50000 OR
                       NOT EXISTS (SELECT 1 FROM @Changes WHERE [ConstantID]=@MovedId)
                        THROW 51031, 'The move request is incomplete or exceeds the safe item limit.', 1;
                    DECLARE @SourceId varchar(128), @MovedVersion binary(8);
                    SELECT @SourceId=[ParentID], @MovedVersion=[WayPointRowVersion]
                    FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@MovedId;
                    IF @MovedVersion IS NULL THROW 51032, 'The moved connection no longer exists.', 1;
                    IF EXISTS (SELECT 1 FROM @Changes AS c LEFT JOIN [dbo].[tblCons] AS t WITH (UPDLOCK,HOLDLOCK)
                        ON t.[ConstantID]=c.[ConstantID] AND t.[WayPointRowVersion]=c.[ExpectedVersion] WHERE t.[ConstantID] IS NULL)
                        THROW 51033, 'A sibling changed while the connection was being moved.', 1;
                    IF @DestinationId IS NOT NULL AND @DestinationId NOT IN ('','0') AND
                       NOT EXISTS (SELECT 1 FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@DestinationId AND [Type]='Container')
                        THROW 51034, 'The destination folder no longer exists.', 1;
                    IF EXISTS (SELECT 1 FROM @Changes WHERE [PositionID] < 0)
                        THROW 51035, 'A move position cannot be negative.', 1;
                    IF EXISTS (SELECT 1 FROM @Changes AS c INNER JOIN [dbo].[tblCons] AS t ON t.[ConstantID]=c.[ConstantID]
                        WHERE c.[ConstantID]=@MovedId AND
                        CASE WHEN c.[ParentID] IS NULL OR c.[ParentID] IN ('','0') THEN '' ELSE c.[ParentID] END <>
                        CASE WHEN @DestinationId IS NULL OR @DestinationId IN ('','0') THEN '' ELSE @DestinationId END)
                        THROW 51036, 'The moved row does not target the requested destination.', 1;
                    IF EXISTS (SELECT 1 FROM @Changes AS c INNER JOIN [dbo].[tblCons] AS t ON t.[ConstantID]=c.[ConstantID]
                        WHERE c.[ConstantID]<>@MovedId AND
                        CASE WHEN c.[ParentID] IS NULL OR c.[ParentID] IN ('','0') THEN '' ELSE c.[ParentID] END <>
                        CASE WHEN t.[ParentID] IS NULL OR t.[ParentID] IN ('','0') THEN '' ELSE t.[ParentID] END)
                        THROW 51037, 'Only the selected connection can change folders during a reorder.', 1;

                    DECLARE @SourceKey varchar(128)=CASE WHEN @SourceId IS NULL OR @SourceId IN ('','0') THEN '' ELSE @SourceId END;
                    DECLARE @DestinationKey varchar(128)=CASE WHEN @DestinationId IS NULL OR @DestinationId IN ('','0') THEN '' ELSE @DestinationId END;
                    IF EXISTS (SELECT 1 FROM [dbo].[tblCons] AS t WITH (UPDLOCK,HOLDLOCK)
                        WHERE CASE WHEN t.[ParentID] IS NULL OR t.[ParentID] IN ('','0') THEN '' ELSE t.[ParentID] END IN (@SourceKey,@DestinationKey)
                          AND NOT EXISTS (SELECT 1 FROM @Changes AS c WHERE c.[ConstantID]=t.[ConstantID]))
                        THROW 51038, 'The sibling set changed. Refresh the tree before moving the connection.', 1;
                    IF EXISTS (SELECT 1 FROM @Changes AS c INNER JOIN [dbo].[tblCons] AS t ON t.[ConstantID]=c.[ConstantID]
                        WHERE CASE WHEN t.[ParentID] IS NULL OR t.[ParentID] IN ('','0') THEN '' ELSE t.[ParentID] END NOT IN (@SourceKey,@DestinationKey))
                        THROW 51039, 'The move request contains a connection outside the source and destination folders.', 1;
                    IF EXISTS (SELECT 1 FROM @Changes AS c GROUP BY CASE WHEN c.[ParentID] IS NULL OR c.[ParentID] IN ('','0') THEN '' ELSE c.[ParentID] END,c.[PositionID] HAVING COUNT(*)>1)
                        THROW 51040, 'The move request would assign duplicate sibling positions.', 1;

                    IF @DestinationId IS NOT NULL AND @DestinationId NOT IN ('','0')
                    BEGIN
                        DECLARE @DestinationIsInSubtree bit=0;
                        ;WITH [Subtree] AS
                        (
                            SELECT [ConstantID],[ParentID],1 AS [Depth] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@MovedId
                            UNION ALL
                            SELECT child.[ConstantID],child.[ParentID],parent.[Depth]+1 FROM [dbo].[tblCons] AS child WITH (UPDLOCK,HOLDLOCK)
                            INNER JOIN [Subtree] AS parent ON child.[ParentID]=parent.[ConstantID] WHERE parent.[Depth]<257
                        )
                        SELECT @DestinationIsInSubtree=1 FROM [Subtree] WHERE [ConstantID]=@DestinationId OPTION (MAXRECURSION 258);
                        IF @DestinationIsInSubtree=1 THROW 51041, 'A folder cannot be moved into itself or one of its descendants.', 1;

                        DECLARE @DestinationDepth int, @SubtreeHeight int;
                        ;WITH [Ancestors] AS
                        (
                            SELECT [ConstantID],[ParentID],1 AS [Depth] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@DestinationId
                            UNION ALL
                            SELECT parent.[ConstantID],parent.[ParentID],child.[Depth]+1 FROM [dbo].[tblCons] AS parent WITH (UPDLOCK,HOLDLOCK)
                            INNER JOIN [Ancestors] AS child ON child.[ParentID]=parent.[ConstantID] WHERE child.[Depth]<257
                        ) SELECT @DestinationDepth=MAX([Depth]) FROM [Ancestors] OPTION (MAXRECURSION 258);
                        ;WITH [Subtree] AS
                        (
                            SELECT [ConstantID],1 AS [Depth] FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK) WHERE [ConstantID]=@MovedId
                            UNION ALL
                            SELECT child.[ConstantID],parent.[Depth]+1 FROM [dbo].[tblCons] AS child WITH (UPDLOCK,HOLDLOCK)
                            INNER JOIN [Subtree] AS parent ON child.[ParentID]=parent.[ConstantID] WHERE parent.[Depth]<257
                        ) SELECT @SubtreeHeight=MAX([Depth]) FROM [Subtree] OPTION (MAXRECURSION 258);
                        IF ISNULL(@DestinationDepth,0)+ISNULL(@SubtreeHeight,0)>256 THROW 51042, 'The move would exceed the supported connection tree depth.', 1;
                    END;

                    DECLARE @OperationId uniqueidentifier=NEWID();
                    DECLARE @ExpectedChanged int=(SELECT COUNT(*) FROM @Changes AS c INNER JOIN [dbo].[tblCons] AS t WITH (UPDLOCK,HOLDLOCK) ON t.[ConstantID]=c.[ConstantID]
                        WHERE t.[PositionID]<>c.[PositionID] OR ISNULL(NULLIF(NULLIF(t.[ParentID],''),'0'),'')<>ISNULL(NULLIF(NULLIF(c.[ParentID],''),'0'),''));
                    DECLARE @Updated TABLE ([ConstantId] uniqueidentifier NOT NULL,[ParentId] uniqueidentifier NULL,[BeforeVersion] binary(8) NOT NULL,[AfterVersion] binary(8) NOT NULL);
                    UPDATE [target]
                    SET [ParentID]=c.[ParentID],[PositionID]=c.[PositionID],[LastChange]=SYSUTCDATETIME()
                    OUTPUT TRY_CONVERT(uniqueidentifier,INSERTED.[ConstantID]),TRY_CONVERT(uniqueidentifier,INSERTED.[ParentID]),
                        DELETED.[WayPointRowVersion],INSERTED.[WayPointRowVersion]
                    INTO @Updated([ConstantId],[ParentId],[BeforeVersion],[AfterVersion])
                    FROM [dbo].[tblCons] AS [target] INNER JOIN @Changes AS c ON c.[ConstantID]=[target].[ConstantID]
                    WHERE [target].[WayPointRowVersion]=c.[ExpectedVersion] AND
                        ([target].[PositionID]<>c.[PositionID] OR ISNULL(NULLIF(NULLIF([target].[ParentID],''),'0'),'')<>ISNULL(NULLIF(NULLIF(c.[ParentID],''),'0'),''));
                    IF (SELECT COUNT(*) FROM @Updated)<>@ExpectedChanged
                        THROW 51043, 'The move did not update every requested row exactly once.', 1;
                    INSERT INTO [dbo].[WayPointConnectionAudit]
                        ([OperationId],[Operation],[ConnectionId],[ParentId],[OccurredAt],[Actor],[BeforeVersion],[AfterVersion],[ItemCount])
                    SELECT @OperationId,'MOVE',[ConstantId],[ParentId],SYSUTCDATETIME(),
                        LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256),[BeforeVersion],[AfterVersion],1 FROM @Updated;
                    SELECT [AfterVersion] FROM @Updated WHERE [ConstantId]=TRY_CONVERT(uniqueidentifier,@MovedId);
                    IF @StartedTransaction = 1 COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @StartedTransaction = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH;
            END
            """;
        await ExecuteAsync(connection, transaction, definition, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task EnsureRestoreProcedureAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyList<SqlColumnSchema> schemaColumns, CancellationToken cancellationToken)
    {
        var restoredColumns = schemaColumns.Where(column => !column.IsIdentity &&
            !column.IsComputed &&
            !column.Name.Equals("WayPointRowVersion", StringComparison.OrdinalIgnoreCase) &&
            !column.DataType.Equals("timestamp", StringComparison.OrdinalIgnoreCase) &&
            !column.DataType.Equals("rowversion", StringComparison.OrdinalIgnoreCase)).ToArray();
        string columns = string.Join(",", restoredColumns.Select(column => $"[{Quote(column.Name)}]"));
        const string definitionTemplate = """
            CREATE OR ALTER PROCEDURE [dbo].[WayPointRestoreBatch]
                @ArchiveBatchId uniqueidentifier
            AS
            BEGIN
                SET NOCOUNT ON;
                SET XACT_ABORT ON;
                DECLARE @StartedTransaction bit = 0;
                IF @@TRANCOUNT = 0 BEGIN BEGIN TRANSACTION; SET @StartedTransaction = 1; END;

                BEGIN TRY
                    DECLARE @LockResult int;
                    EXEC @LockResult = sys.sp_getapplock @Resource=N'WayPoint.SqlConnectionMutations', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=8000;
                    IF @LockResult < 0 THROW 51050, 'Another WayPoint user is changing the connection tree.', 1;
                    IF @ArchiveBatchId IS NULL THROW 51051, 'An archive batch is required.', 1;
                    IF EXISTS (SELECT 1 FROM [dbo].[WayPointConnectionAudit] WITH (UPDLOCK,HOLDLOCK) WHERE [OperationId]=@ArchiveBatchId AND [Operation]='RESTORE')
                        THROW 51052, 'This archive batch has already been restored.', 1;
                    DECLARE @ArchiveCount bigint=(SELECT COUNT_BIG(*) FROM [dbo].[WayPointConnectionArchive] WITH (UPDLOCK,HOLDLOCK) WHERE [ArchiveBatchId]=@ArchiveBatchId);
                    IF @ArchiveCount<1 OR @ArchiveCount>50000 THROW 51053, 'The selected archive is empty or exceeds the supported item limit.', 1;
                    IF (SELECT COUNT_BIG(*) FROM [dbo].[tblCons] WITH (UPDLOCK,HOLDLOCK))+@ArchiveCount>50000
                        THROW 51054, 'The restore would exceed the supported connection count.', 1;
                    IF EXISTS (SELECT 1 FROM [dbo].[WayPointConnectionArchive] WHERE [ArchiveBatchId]=@ArchiveBatchId GROUP BY [ConstantID] HAVING COUNT_BIG(*)>1)
                        THROW 51055, 'The archive batch contains duplicate connection identifiers.', 1;
                    IF EXISTS (SELECT 1 FROM [dbo].[WayPointConnectionArchive] AS a WHERE a.[ArchiveBatchId]=@ArchiveBatchId
                        AND EXISTS (SELECT 1 FROM [dbo].[tblCons] AS c WITH (UPDLOCK,HOLDLOCK) WHERE c.[ConstantID]=a.[ConstantID]))
                        THROW 51056, 'A connection with an archived identifier already exists.', 1;
                    IF EXISTS (SELECT 1 FROM [dbo].[WayPointConnectionArchive] AS a
                        INNER JOIN [dbo].[WayPointConnectionArchive] AS newer ON newer.[ConstantID]=a.[ConstantID] AND newer.[ArchiveBatchId]<>a.[ArchiveBatchId] AND newer.[ArchivedAt]>a.[ArchivedAt]
                        WHERE a.[ArchiveBatchId]=@ArchiveBatchId)
                        THROW 51057, 'A newer deletion exists for one of these connection IDs. Restore the newest archive first.', 1;
                    IF EXISTS (SELECT 1 FROM [dbo].[WayPointConnectionArchive] AS a
                        WHERE a.[ArchiveBatchId]=@ArchiveBatchId AND a.[ParentID] IS NOT NULL AND a.[ParentID] NOT IN ('','0')
                          AND NOT EXISTS (SELECT 1 FROM [dbo].[tblCons] AS p WITH (UPDLOCK,HOLDLOCK) WHERE p.[ConstantID]=a.[ParentID] AND p.[Type]='Container')
                          AND NOT EXISTS (SELECT 1 FROM [dbo].[WayPointConnectionArchive] AS p WHERE p.[ArchiveBatchId]=@ArchiveBatchId AND p.[ConstantID]=a.[ParentID] AND p.[Type]='Container'))
                        THROW 51058, 'An archived connection has a missing parent or invalid parent folder.', 1;

                    DECLARE @ExternalParentDepths TABLE ([ParentID] varchar(128) NOT NULL PRIMARY KEY, [ParentDepth] int NOT NULL);
                    ;WITH [LiveAncestors] AS
                    (
                        SELECT c.[ConstantID] AS [SeedParentID],c.[ConstantID],c.[ParentID],1 AS [Depth],
                            CONVERT(varchar(max),'/'+c.[ConstantID]+'/') AS [Path]
                        FROM [dbo].[tblCons] AS c WITH (UPDLOCK,HOLDLOCK)
                        WHERE EXISTS
                        (
                            SELECT 1 FROM [dbo].[WayPointConnectionArchive] AS a
                            WHERE a.[ArchiveBatchId]=@ArchiveBatchId AND a.[ParentID]=c.[ConstantID]
                                AND a.[ParentID] IS NOT NULL AND a.[ParentID] NOT IN ('','0')
                        )
                        UNION ALL
                        SELECT ancestors.[SeedParentID],parent.[ConstantID],parent.[ParentID],ancestors.[Depth]+1,
                            ancestors.[Path]+parent.[ConstantID]+'/'
                        FROM [dbo].[tblCons] AS parent WITH (UPDLOCK,HOLDLOCK)
                        INNER JOIN [LiveAncestors] AS ancestors ON parent.[ConstantID]=ancestors.[ParentID]
                        WHERE ancestors.[Depth]<258 AND ancestors.[Path] NOT LIKE '%/'+parent.[ConstantID]+'/%'
                    )
                    INSERT INTO @ExternalParentDepths ([ParentID],[ParentDepth])
                    SELECT [SeedParentID],MAX([Depth])
                    FROM [LiveAncestors]
                    WHERE [ParentID] IS NULL OR [ParentID] IN ('','0')
                    GROUP BY [SeedParentID]
                    OPTION (MAXRECURSION 259);

                    DECLARE @Reachable bigint, @MaximumDepth int;
                    ;WITH [RestoreTree] AS
                    (
                        SELECT a.[ConstantID],a.[ParentID],COALESCE(p.[ParentDepth],0)+1 AS [Depth],
                            CONVERT(varchar(max),'/'+a.[ConstantID]+'/') AS [Path]
                        FROM [dbo].[WayPointConnectionArchive] AS a
                        LEFT JOIN @ExternalParentDepths AS p ON p.[ParentID]=a.[ParentID]
                        WHERE a.[ArchiveBatchId]=@ArchiveBatchId AND
                            (a.[ParentID] IS NULL OR a.[ParentID] IN ('','0') OR p.[ParentID] IS NOT NULL)
                        UNION ALL
                        SELECT child.[ConstantID],child.[ParentID],parent.[Depth]+1,parent.[Path]+child.[ConstantID]+'/'
                        FROM [dbo].[WayPointConnectionArchive] AS child
                        INNER JOIN [RestoreTree] AS parent ON child.[ParentID]=parent.[ConstantID]
                        WHERE child.[ArchiveBatchId]=@ArchiveBatchId AND parent.[Depth]<257
                            AND parent.[Path] NOT LIKE '%/'+child.[ConstantID]+'/%'
                    )
                    SELECT @Reachable=COUNT_BIG(*),@MaximumDepth=MAX([Depth]) FROM [RestoreTree] OPTION (MAXRECURSION 258);
                    IF @Reachable<>@ArchiveCount OR @MaximumDepth>256
                        THROW 51059, 'The archived tree contains a missing parent, a cycle, or exceeds the supported depth.', 1;

                    INSERT INTO [dbo].[tblCons] ({columns})
                    SELECT {columns} FROM [dbo].[WayPointConnectionArchive] WHERE [ArchiveBatchId]=@ArchiveBatchId;
                    IF @@ROWCOUNT<>@ArchiveCount THROW 51060, 'The archive batch was not restored completely.', 1;
                    INSERT INTO [dbo].[WayPointConnectionAudit]
                        ([OperationId],[Operation],[ConnectionId],[ParentId],[OccurredAt],[Actor],[BeforeVersion],[AfterVersion],[ItemCount])
                    VALUES (@ArchiveBatchId,'RESTORE',NULL,NULL,SYSUTCDATETIME(),LEFT(COALESCE(NULLIF(ORIGINAL_LOGIN(),N''),N'<unknown>'),256),NULL,NULL,CONVERT(int,@ArchiveCount));
                    SELECT CONVERT(int,@ArchiveCount);
                    IF @StartedTransaction = 1 COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @StartedTransaction = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH;
            END
            """;
        string definition = definitionTemplate.Replace("{columns}", columns, StringComparison.Ordinal);
        await ExecuteAsync(connection, transaction, definition, cancellationToken).ConfigureAwait(false);
    }

    internal static DataTable BuildValuesTable(IReadOnlyDictionary<string, object?> values,
        IReadOnlyList<SqlColumnSchema> columns, IReadOnlySet<string>? includeFields = null)
    {
        var table = new DataTable();
        table.Columns.Add("FieldName", typeof(string));
        table.Columns.Add("FieldValue", typeof(string));
        table.Columns.Add("IsNull", typeof(bool));
        foreach (var column in columns)
        {
            if (includeFields is not null && !includeFields.Contains(column.Name)) continue;
            if (!values.TryGetValue(column.Name, out var value)) continue;
            string? text = FormatValue(value);
            table.Rows.Add(column.Name, (object?)text ?? DBNull.Value, value is null or DBNull);
        }
        return table;
    }

    private static string ValueExpression(SqlColumnSchema column)
    {
        string name = Literal(column.Name);
        string type = SqlType(column);
        return $"(SELECT CASE WHEN [IsNull]=1 THEN CAST(NULL AS {type}) ELSE TRY_CONVERT({type},[FieldValue]) END FROM @Values WHERE [FieldName]=N'{name}')";
    }

    private static string ConversionCheck(SqlColumnSchema column)
    {
        string name = Literal(column.Name);
        string type = SqlType(column);
        string invalid = $"TRY_CONVERT({type},[FieldValue]) IS NULL";
        if (column.MaxLengthBytes != -1 && (column.DataType.Equals("nvarchar", StringComparison.OrdinalIgnoreCase) || column.DataType.Equals("nchar", StringComparison.OrdinalIgnoreCase)))
            invalid += $" OR DATALENGTH([FieldValue])>{column.MaxLengthBytes}";
        else if (column.MaxLengthBytes != -1 && (column.DataType.Equals("varchar", StringComparison.OrdinalIgnoreCase) || column.DataType.Equals("char", StringComparison.OrdinalIgnoreCase)))
            invalid += $" OR DATALENGTH(CONVERT(varchar(max),[FieldValue]))>{column.MaxLengthBytes}";
        return $"IF EXISTS (SELECT 1 FROM @Values WHERE [FieldName]=N'{name}' AND [IsNull]=0 AND ({invalid})) THROW 51007, 'Connection field {Literal(column.Name)} has an invalid value or exceeds its SQL column size.', 1;";
    }

    internal static string SqlType(SqlColumnSchema column)
    {
        string type = column.DataType.ToLowerInvariant();
        return type switch
        {
            "varchar" or "char" => $"{type}({(column.MaxLengthBytes == -1 ? "max" : column.MaxLengthBytes.ToString(CultureInfo.InvariantCulture))})",
            "nvarchar" or "nchar" => $"{type}({(column.MaxLengthBytes == -1 ? "max" : (column.MaxLengthBytes / 2).ToString(CultureInfo.InvariantCulture))})",
            "int" or "bigint" or "smallint" or "tinyint" or "bit" or "datetime" or "float" => type,
            "datetime2" => $"datetime2({column.Scale.ToString(CultureInfo.InvariantCulture)})",
            _ => throw new InvalidDataException($"The mapped mRemoteNG column {column.Name} uses unsupported SQL type {column.DataType}.")
        };
    }

    private static string? FormatValue(object? value) => value switch
    {
        null or DBNull => null,
        bool boolean => boolean ? "1" : "0",
        DateTime dateTime => dateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? "",
        _ => value.ToString() ?? ""
    };

    private static Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        return ExecuteCoreAsync(connection, transaction, sql, cancellationToken);
    }

    private static async Task ExecuteCoreAsync(SqlConnection connection, SqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 30;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Quote(string value) => value.Replace("]", "]]", StringComparison.Ordinal);
    private static string Literal(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
