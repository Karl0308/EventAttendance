using System.Data.Common;
using EAMS.Application.Abstractions;
using EAMS.Domain;
using EAMS.Infrastructure.Data;
using EAMS.Tests.Integration.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace EAMS.Tests.Integration;

/// <summary>
/// <b>D-106 — the rotation's revoke and its successor insert are one unit.</b> Each test injects the failure
/// a reload or a recycle produces in the wild — an abort between the two writes, a commit whose
/// acknowledgement is lost, a second tab racing the first — and pins what the family looks like afterwards.
///
/// <para>
/// Nothing here relaxes replay detection: <see cref="RefreshTokenRotationTests"/> still pins that a rotated
/// token presented again burns the family. These tests are about the server never <em>itself</em> producing
/// that state from a failure it caused.
/// </para>
/// </summary>
[Collection(DatabaseCollection.Name)]
public class RefreshTokenAtomicRotationTests : IntegrationTest
{
    public RefreshTokenAtomicRotationTests(SqlServerFixture sql) : base(sql) { }

    private const string Password = "a sufficiently long passphrase";

    /// <summary>Long enough for a slow CI container; a hang fails rather than stalls the run.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    // ------------------------------------------------------------------------------ (a) abort

    /// <summary>
    /// An abort after the compare-and-swap but before the successor insert rolls the revoke back: the token
    /// the browser still holds is live and its next refresh succeeds. Before D-106 the revoke had already
    /// committed on its own, the family had no live token, and the user was signed out by a server fault.
    /// </summary>
    [Fact]
    public async Task An_abort_between_the_revoke_and_the_insert_rolls_back_and_the_token_still_works()
    {
        var (_, userId) = await ArrangeUserAsync();
        var issued = await IssueAsync(userId);

        var abort = new AbortBetweenRevokeAndInsert();
        await using (var db = ContextWith(abort))
        {
            var thrown = await Assert.ThrowsAnyAsync<Exception>(
                () => RefreshTokensOn(db).RotateAsync(issued.Token!, "browser", null));
            Assert.Contains(Chain(thrown), e => e is InjectedAbort);
        }

        Assert.True(abort.SawSwap, "The abort struck before the revoke ran, so nothing here was between the two.");

        var row = await ReadAsync(IdOf(issued.Token!));
        Assert.True(row.RevokedAt is null, "The revoke committed without its successor: the family has no live token.");
        Assert.Null(row.ReplacedByTokenId);
        Assert.Equal(1, await FamilySizeAsync(issued.FamilyId));

        await using var retry = NewDbContext();
        Assert.Equal(
            RefreshTokenOutcome.Rotated,
            (await RefreshTokensOn(retry).RotateAsync(issued.Token!, "browser", null)).Outcome);
    }

    // ------------------------------------------------------------------- (b) lost commit ack

    /// <summary>
    /// The commit reaches the server, the acknowledgement does not, and the execution strategy re-runs the
    /// unit. The retry's compare-and-swap finds the row already revoked — by itself — and must recognise its
    /// own successor id rather than report a replay and burn the session it has just renewed.
    /// </summary>
    [Fact]
    public async Task A_retried_rotation_whose_commit_ack_was_lost_does_not_burn_the_family()
    {
        var (_, userId) = await ArrangeUserAsync();
        var issued = await IssueAsync(userId);

        var fault = new FaultAfterFirstCommit();
        RefreshTokenRotation rotated;
        await using (var db = RetryingContextWith(fault))
            rotated = await RefreshTokensOn(db).RotateAsync(issued.Token!, "browser", null);

        Assert.True(fault.Fired, "No fault was injected after the commit, so nothing here was a retry.");
        Assert.Equal(RefreshTokenOutcome.Rotated, rotated.Outcome);

        // The token handed back is the one the first attempt committed — not a second successor.
        var predecessor = await ReadAsync(IdOf(issued.Token!));
        Assert.Equal(IdOf(rotated.Token!), predecessor.ReplacedByTokenId);
        Assert.Equal(2, await FamilySizeAsync(issued.FamilyId));
        Assert.Equal(IdOf(rotated.Token!), Assert.Single(await LiveTokensAsync(issued.FamilyId)));

        await using var next = NewDbContext();
        Assert.Equal(
            RefreshTokenOutcome.Rotated,
            (await RefreshTokensOn(next).RotateAsync(rotated.Token!, "browser", null)).Outcome);
    }

    // ------------------------------------------------------------- (c) two concurrent rotations

    /// <summary>
    /// Two tabs redeem one token. B reads it live, then A swaps and holds its transaction open while B's
    /// compare-and-swap waits on A's row lock. When A commits, B's swap affects nothing, B is a replay, and —
    /// observed at the instant before B burns the family — the family holds exactly one live token, A's.
    /// B's own successor was never written. Then B burns the family, as replay detection requires.
    /// </summary>
    [Fact]
    public async Task Two_concurrent_rotations_leave_one_winner_and_never_two_live_tokens()
    {
        var (_, userId) = await ArrangeUserAsync();
        var issued = await IssueAsync(userId);

        var aCommit = new HoldAtCommit();
        var bGates = new HoldAtSwapAndBurn();

        await using var aDb = ContextWith(aCommit);
        await using var bDb = ContextWith(bGates);

        var b = Task.Run(() => RefreshTokensOn(bDb).RotateAsync(issued.Token!, "tab-b", null));
        await ReachedOrFailAsync(bGates.Swap, b, "B never reached its compare-and-swap.");

        var a = Task.Run(() => RefreshTokensOn(aDb).RotateAsync(issued.Token!, "tab-a", null));
        await ReachedOrFailAsync(aCommit.Commit, a, "A never reached its commit.");

        bGates.Swap.Release();
        Assert.True(await SomeoneIsBlockedAsync(), "B's compare-and-swap never waited on A's open transaction.");

        aCommit.Commit.Release();
        var aResult = await a.WaitAsync(Patience);
        Assert.Equal(RefreshTokenOutcome.Rotated, aResult.Outcome);

        await ReachedOrFailAsync(bGates.Burn, b, "B finished without burning the family — it was not treated as a replay.");

        Assert.Equal(IdOf(aResult.Token!), Assert.Single(await LiveTokensAsync(issued.FamilyId)));
        Assert.Equal(2, await FamilySizeAsync(issued.FamilyId));

        bGates.Burn.Release();
        var bResult = await b.WaitAsync(Patience);
        Assert.Equal(RefreshTokenOutcome.ReplayDetected, bResult.Outcome);
        Assert.Empty(await LiveTokensAsync(issued.FamilyId));
    }

    // --------------------------------------------------------- (d) retry after a rolled-back commit

    /// <summary>
    /// The commit itself fails, so the whole unit rolls back — the revoke and the successor insert both —
    /// and the execution strategy re-runs it. The retry must insert the successor again: SwapAsync saved
    /// with <c>acceptAllChangesOnSuccess: false</c> precisely so the rolled-back insert is still Added. Were
    /// it accepted, the retry would revoke the presented token, point it at a successor that was never
    /// written, report Rotated, and hand the browser a token with no row — signed out on its next refresh.
    /// </summary>
    [Fact]
    public async Task A_retry_after_a_rolled_back_commit_inserts_the_successor_again()
    {
        var (_, userId) = await ArrangeUserAsync();
        var issued = await IssueAsync(userId);

        var fault = new FaultAtFirstCommit();
        RefreshTokenRotation rotated;
        await using (var db = RetryingContextWith(fault))
            rotated = await RefreshTokensOn(db).RotateAsync(issued.Token!, "browser", null);

        Assert.True(fault.Fired, "No fault was injected at the commit, so nothing here was rolled back and retried.");
        Assert.Equal(RefreshTokenOutcome.Rotated, rotated.Outcome);

        var successorId = IdOf(rotated.Token!);
        await using (var db = NewDbContext())
            Assert.True(
                await db.RefreshTokens.AsNoTracking().AnyAsync(t => t.Id == successorId),
                "The retry reported Rotated but never re-inserted the successor the rollback discarded.");

        Assert.Equal(successorId, (await ReadAsync(IdOf(issued.Token!))).ReplacedByTokenId);
        Assert.Equal(2, await FamilySizeAsync(issued.FamilyId));
        Assert.Equal(successorId, Assert.Single(await LiveTokensAsync(issued.FamilyId)));

        await using var next = NewDbContext();
        Assert.Equal(
            RefreshTokenOutcome.Rotated,
            (await RefreshTokensOn(next).RotateAsync(rotated.Token!, "browser", null)).Outcome);
    }

    // ================================================================================ plumbing

    private async Task<(Guid SchoolId, Guid UserId)> ArrangeUserAsync()
    {
        Guid schoolId;
        await using (var db = NewDbContext())
        {
            var school = TestData.NewSchool();
            db.Schools.Add(school);
            await db.SaveChangesAsync();
            schoolId = school.Id;
        }

        return (schoolId, await CreateUserAsync(schoolId, "user@test.local", Password));
    }

    private async Task<RefreshTokenRotation> IssueAsync(Guid userId)
    {
        await using var db = NewDbContext();
        return await RefreshTokensOn(db).IssueAsync(userId, "browser", null);
    }

    private EamsDbContext ContextWith(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<EamsDbContext>()
            .UseSqlServer(Sql.ConnectionString)
            .AddInterceptors(interceptors)
            .Options, School);

    private EamsDbContext RetryingContextWith(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<EamsDbContext>()
            .UseSqlServer(Sql.ConnectionString, sql => sql.ExecutionStrategy(d => new RetryInjectedFaults(d)))
            .AddInterceptors(interceptors)
            .Options, School);

    private async Task<RefreshToken> ReadAsync(Guid tokenId)
    {
        await using var db = NewDbContext();
        return await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Id == tokenId);
    }

    private async Task<int> FamilySizeAsync(Guid familyId)
    {
        await using var db = NewDbContext();
        return await db.RefreshTokens.AsNoTracking().CountAsync(t => t.FamilyId == familyId);
    }

    private async Task<List<Guid>> LiveTokensAsync(Guid familyId)
    {
        await using var db = NewDbContext();
        return await db.RefreshTokens.AsNoTracking()
            .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
            .Select(t => t.Id)
            .ToListAsync();
    }

    private static Guid IdOf(string token)
    {
        Assert.True(RefreshTokenValue.TryParse(token, out var id, out _));
        return id;
    }

    private static IEnumerable<Exception> Chain(Exception? e)
    {
        for (; e is not null; e = e.InnerException) yield return e;
    }

    private static async Task ReachedOrFailAsync(Gate gate, Task worker, string failure)
    {
        var first = await Task.WhenAny(gate.Reached, worker).WaitAsync(Patience);
        if (first == worker)
        {
            await worker; // surfaces the worker's exception, if it threw
            Assert.Fail(failure);
        }
    }

    /// <summary>True once any request on this database is waiting on another session's lock.</summary>
    private async Task<bool> SomeoneIsBlockedAsync()
    {
        await using var probe = new SqlConnection(Sql.ConnectionString);
        await probe.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND blocking_session_id <> 0;",
            probe);

        var deadline = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < deadline)
        {
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) > 0) return true;
            await Task.Delay(PollInterval);
        }

        return false;
    }

    /// <summary>One pause point: the worker signals it has arrived, then waits to be let through.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _used;

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        /// <summary>Pauses the first caller only; later callers pass straight through.</summary>
        public async Task PassAsync()
        {
            if (Interlocked.Exchange(ref _used, 1) == 1) return;
            _reached.TrySetResult();
            await _released.Task.WaitAsync(Patience);
        }
    }

    private static bool IsSwap(DbCommand c) =>
        c.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
        && c.CommandText.Contains("[RefreshTokens]", StringComparison.Ordinal)
        && c.CommandText.Contains("[ReplacedByTokenId]", StringComparison.Ordinal);

    private static bool IsFamilyBurn(DbCommand c) =>
        c.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
        && c.CommandText.Contains("[RefreshTokens]", StringComparison.Ordinal)
        && c.CommandText.Contains("[FamilyId] =", StringComparison.Ordinal);

    private sealed class InjectedAbort() : Exception("Injected: the request died between the revoke and the insert.");

    /// <summary>Throws at the successor's SaveChanges, once the compare-and-swap has run in the same unit.</summary>
    private sealed class AbortBetweenRevokeAndInsert : DbCommandInterceptor, ISaveChangesInterceptor
    {
        public bool SawSwap { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (IsSwap(command)) SawSwap = true;
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            SawSwap ? throw new InjectedAbort() : ValueTask.FromResult(result);
    }

    private sealed class InjectedCommitFault() : Exception("Injected after a successful commit: the ack was lost.");

    /// <summary>Throws once, after the first transaction commit has reached the server.</summary>
    private sealed class FaultAfterFirstCommit : DbTransactionInterceptor
    {
        public bool Fired { get; private set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Fired) return Task.CompletedTask;
            Fired = true;
            throw new InjectedCommitFault();
        }
    }

    private sealed class InjectedPreCommitFault() : Exception("Injected before the commit: the unit rolls back.");

    /// <summary>Throws once, as the first transaction commit is about to run, so that unit rolls back.</summary>
    private sealed class FaultAtFirstCommit : DbTransactionInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Fired) return ValueTask.FromResult(result);
            Fired = true;
            throw new InjectedPreCommitFault();
        }
    }

    /// <summary>Retries only the injected faults, at once, so the tests are fast and deterministic.</summary>
    private sealed class RetryInjectedFaults(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 2, maxRetryDelay: TimeSpan.FromMilliseconds(1))
    {
        protected override bool ShouldRetryOn(Exception exception) =>
            exception is InjectedCommitFault or InjectedPreCommitFault;

        protected override TimeSpan? GetNextDelay(Exception lastException) =>
            base.GetNextDelay(lastException) is null ? null : TimeSpan.Zero;
    }

    /// <summary>Holds A's transaction open at its commit — after the swap and the insert, locks held.</summary>
    private sealed class HoldAtCommit : DbTransactionInterceptor
    {
        public Gate Commit { get; } = new();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            await Commit.PassAsync();
            return result;
        }
    }

    /// <summary>Holds B just before its compare-and-swap, and again just before it burns the family.</summary>
    private sealed class HoldAtSwapAndBurn : DbCommandInterceptor
    {
        public Gate Swap { get; } = new();

        public Gate Burn { get; } = new();

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (IsSwap(command)) await Swap.PassAsync();
            else if (IsFamilyBurn(command)) await Burn.PassAsync();
            return result;
        }
    }
}
