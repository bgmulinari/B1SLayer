using Microsoft.Extensions.Caching.Distributed;

namespace B1SLayer.Test;

/// <summary>
///     Covers the logins of connections sharing one session: within the process and, through an
///     <see cref="ISLSessionLock" />, across processes.
/// </summary>
public class SLSessionSharingTests
{
    private const string UnauthorizedResponse = "{\"error\":{\"message\":{\"value\":\"Invalid session\"}}}";

    private static readonly SLLoginResponse LoginResponse = new() { SessionId = "00000000-0000-0000-0000-000000000000", Version = "1000000", SessionTimeout = 30 };

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task ConcurrentColdStart_AcrossConnections_PerformsSingleLogin(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login")
            .WithDelay(TimeSpan.FromMilliseconds(100))
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var userName = NewUserName();
        var connections = Enumerable.Range(0, 5).Select(_ => CreateConnection(version, userName, httpTest)).ToList();

        await Task.WhenAll(connections.Select(x => x.Request("Orders").GetStringAsync()));

        // The delayed login keeps every connection waiting for the same session, which only the first one obtains
        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(1);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=session").Times(5);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task ExpiredSession_AcrossConnections_PerformsSingleLogin(string version)
    {
        var expired = false;
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login")
            .WithDelay(TimeSpan.FromMilliseconds(100))
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "first" })
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "second" });
        httpTest.ForCallsTo("*/b1s/v*/Orders")
            .With(call => Volatile.Read(ref expired) && call.Headers.Any(x => x.Key == "Cookie" && x.Value.Contains("B1SESSION=first")))
            .RespondWith(UnauthorizedResponse, 401);
        httpTest.RespondWith("{}");
        var userName = NewUserName();
        var connections = Enumerable.Range(0, 5).Select(_ => CreateConnection(version, userName, httpTest)).ToList();

        foreach (var connection in connections)
        {
            connection.RetryDelay = TimeSpan.Zero;
            await connection.Request("Orders").GetStringAsync();
        }

        Volatile.Write(ref expired, true);
        await Task.WhenAll(connections.Select(x => x.Request("Orders").GetStringAsync()));

        // Every connection has its request rejected, and they replace the session they share with a single login
        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(2);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=second").Times(5);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task LoginAsync_AcrossConnections_AlwaysLogsIn(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        var userName = NewUserName();
        var connections = Enumerable.Range(0, 3).Select(_ => CreateConnection(version, userName, httpTest)).ToList();

        await Task.WhenAll(connections.Select(x => x.LoginAsync()));

        // An explicit login is performed regardless of the session state, so it is never skipped
        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(3);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task LoginInProgress_OfAnotherSession_IsNotWaitedFor(string version)
    {
        var slowHttpTest = new MockHttp();
        slowHttpTest.ForCallsTo("*/b1s/v*/Login").WithDelay(TimeSpan.FromSeconds(30)).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "slow" });
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var slowConnection = CreateConnection(version, NewUserName(), slowHttpTest);
        var connection = CreateConnection(version, NewUserName(), httpTest);

        using var cts = new CancellationTokenSource();
        var slowRequest = slowConnection.Request("Orders").GetStringAsync(cts.Token);
        await WaitUntilAsync(() => slowHttpTest.CallLog.Count == 1);

        await connection.Request("Orders").GetStringAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(slowRequest.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowRequest);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task LoginInProgress_OfAConnectionWithItsOwnCacheInstance_IsWaitedFor(string version)
    {
        var firstHttpTest = new MockHttp();
        firstHttpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "first" });
        firstHttpTest.RespondWith("{}");
        var secondHttpTest = new MockHttp();
        secondHttpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "second" });
        secondHttpTest.RespondWith("{}");
        var userName = NewUserName();
        var first = CreateConnection(version, userName, firstHttpTest, x => x.DistributedCache = new SimpleMemoryDistributedCache());
        var second = CreateConnection(version, userName, secondHttpTest, x => x.DistributedCache = new SimpleMemoryDistributedCache());
        var loginStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loginReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Keeps the login of the first connection in progress until released
        first.BeforeCall(async call =>
        {
            if (call.RequestMessage.RequestUri.AbsolutePath.EndsWith("/Login"))
            {
                loginStarted.SetResult();
                await loginReleased.Task;
            }
        });

        var firstRequest = first.Request("Orders").GetStringAsync();
        await loginStarted.Task;
        var secondRequest = second.Request("Orders").GetStringAsync();
        await Task.Delay(100);

        // The turns go by the cache key alone, so separate cache instances, as for the same store, don't get around them
        Assert.Empty(secondHttpTest.CallLog);

        loginReleased.SetResult();
        await Task.WhenAll(firstRequest, secondRequest);

        // Each cache being a store of its own here, the second connection finds no session in its own and logs in next
        secondHttpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(1);
        secondHttpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=second").Times(1);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task CancelledLogin_LetsTheNextConnectionLogIn(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login")
            .WithDelay(TimeSpan.FromMilliseconds(200))
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var userName = NewUserName();
        var cancelledConnection = CreateConnection(version, userName, httpTest);
        var connection = CreateConnection(version, userName, httpTest);

        using var cts = new CancellationTokenSource();
        var cancelledRequest = cancelledConnection.Request("Orders").GetStringAsync(cts.Token);
        await WaitUntilAsync(() => httpTest.CallLog.Count == 1);
        var request = connection.Request("Orders").GetStringAsync();

        cts.Cancel();

        // The cancellation only concerns its caller: the connection waiting behind it logs in by itself
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledRequest);
        await request;
        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(2);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=session").Times(1);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task FailedLogin_LetsTheNextConnectionLogIn(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login")
            .WithDelay(TimeSpan.FromMilliseconds(100))
            .RespondWith("{\"error\":{\"message\":{\"value\":\"Bad gateway\"}}}", 502)
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var userName = NewUserName();
        var connections = Enumerable.Range(0, 5).Select(_ => CreateConnection(version, userName, httpTest)).ToList();
        connections.ForEach(x => x.RetryDelay = TimeSpan.Zero);

        await Task.WhenAll(connections.Select(x => x.Request("Orders").GetStringAsync()));

        // The failure is retried once, by whichever connection gets the next turn, and not once per connection
        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(2);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=session").Times(5);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task LoginInProgress_WaitedForLongerThanALoginMayTake_TimesOutWithoutLoggingIn(string version)
    {
        var hangingHttpTest = new MockHttp();
        hangingHttpTest.ForCallsTo("*/b1s/v*/Login").WithDelay(TimeSpan.FromSeconds(30)).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "hanging" });
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var sessionLock = new TestSessionLock();
        var userName = NewUserName();
        var hangingConnection = CreateConnection(version, userName, hangingHttpTest);
        var connection = CreateConnection(version, userName, httpTest, x =>
        {
            x.SessionLock = sessionLock;
            x.LoginTimeout = TimeSpan.FromMilliseconds(100);
        });

        using var cts = new CancellationTokenSource();
        var hangingRequest = hangingConnection.Request("Orders").GetStringAsync(cts.Token);
        await WaitUntilAsync(() => hangingHttpTest.CallLog.Count == 1);

        var exception = await Assert.ThrowsAsync<SLTimeoutException>(() => connection.Request("Orders").GetStringAsync());

        // Every caller that has waited long enough logging in anyway would be a burst of logins on a server that isn't answering
        Assert.True(exception.IsLoginFailure);
        Assert.False(exception.RequestMayHaveBeenSent);
        Assert.Empty(httpTest.CallLog);
        Assert.Empty(sessionLock.AcquiredKeys);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hangingRequest);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task LoginInProgress_CancelledWhileWaitingForIt_ThrowsWithTheCallerToken(string version)
    {
        var hangingHttpTest = new MockHttp();
        hangingHttpTest.ForCallsTo("*/b1s/v*/Login").WithDelay(TimeSpan.FromSeconds(30)).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "hanging" });
        var httpTest = new MockHttp();
        var userName = NewUserName();
        var hangingConnection = CreateConnection(version, userName, hangingHttpTest);
        var connection = CreateConnection(version, userName, httpTest);

        using var hangingCts = new CancellationTokenSource();
        var hangingRequest = hangingConnection.Request("Orders").GetStringAsync(hangingCts.Token);
        await WaitUntilAsync(() => hangingHttpTest.CallLog.Count == 1);

        using var cts = new CancellationTokenSource();
        var request = connection.Request("Orders").GetStringAsync(cts.Token);
        await WaitUntilAsync(() => !request.IsCompleted);
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.Empty(httpTest.CallLog);
        hangingCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hangingRequest);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task CallEventHandlerOfALogin_NeedingTheSameSession_LogsInWithoutWaiting(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var sessionLock = new TestSessionLock();
        var userName = NewUserName();
        var connection = CreateConnection(version, userName, httpTest, x => x.SessionLock = sessionLock);
        var loggingConnection = CreateConnection(version, userName, httpTest, x => x.SessionLock = sessionLock);
        var logged = false;

        // A handler recording the calls of one connection through another one, which uses the same session
        connection.BeforeCall(async _ =>
        {
            if (!logged)
            {
                logged = true;
                await loggingConnection.Request("U_LOG").PostAsync(new { Message = "call" });
            }
        });

        await connection.Request("Orders").GetStringAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // The handler runs in the login of the first connection, whose turn and lock it can't wait for
        httpTest.ShouldHaveCalled("*/b1s/v*/U_LOG").Times(1);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").Times(1);
        Assert.Single(sessionLock.AcquiredKeys);
        Assert.False(SessionLoginGate.IsInUse(connection.SessionCacheKey));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionCacheKey_ChangedDuringTheLogin_DoesNotMoveTheSession(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        var connection = CreateConnection(version, NewUserName(), httpTest);
        var originalKey = connection.SessionCacheKey;
        var changedKey = $"{originalKey}:changed";
        connection.BeforeCall(_ => connection.SessionCacheKey = changedKey);

        await connection.LoginAsync();

        Assert.NotNull(await connection.DistributedCache.GetStringAsync(originalKey));
        Assert.Null(await connection.DistributedCache.GetStringAsync(changedKey));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task UnparseableCachedSession_IsReplacedByTheLogin(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var userName = NewUserName();
        var connections = Enumerable.Range(0, 5).Select(_ => CreateConnection(version, userName, httpTest)).ToList();
        await connections[0].DistributedCache.SetStringAsync(connections[0].SessionCacheKey, "not a session");

        await Task.WhenAll(connections.Select(x => x.Request("Orders").GetStringAsync()));

        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(1);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=session").Times(5);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task Logout_SessionReplacedMeanwhile_KeepsTheNewSession(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "first" });
        httpTest.RespondWith("{}");
        var connection = CreateConnection(version, NewUserName(), httpTest);
        await connection.LoginAsync();
        var replacingJar = new SLCookieJar();
        replacingJar.AddOrReplace(new SLCookie { Name = "B1SESSION", Value = "second" });
        var replacingValue = replacingJar.Serialize();

        // Simulates another connection replacing the session while the logout of the previous one is on its way
        connection.AfterCall(_ => connection.DistributedCache.SetString(connection.SessionCacheKey, replacingValue));

        await connection.LogoutAsync();

        httpTest.ShouldHaveCalled("*/b1s/v*/Logout").WithHeader("Cookie", "B1SESSION=first").Times(1);
        Assert.Equal(replacingValue, await connection.DistributedCache.GetStringAsync(connection.SessionCacheKey));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task Logout_RemovesTheSessionItEnded(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var connection = CreateConnection(version, NewUserName(), httpTest);
        await connection.LoginAsync();

        await connection.LogoutAsync();

        Assert.Null(await connection.DistributedCache.GetStringAsync(connection.SessionCacheKey));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task Login_OnceCompleted_LeavesNoGateBehind(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login")
            .RespondWith("{\"error\":{\"message\":{\"value\":\"Bad gateway\"}}}", 502)
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var userName = NewUserName();
        var connections = Enumerable.Range(0, 5).Select(_ => CreateConnection(version, userName, httpTest)).ToList();
        connections.ForEach(x => x.RetryDelay = TimeSpan.Zero);

        await Task.WhenAll(connections.Select(x => x.Request("Orders").GetStringAsync()));

        Assert.False(SessionLoginGate.IsInUse(connections[0].SessionCacheKey));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_IsHeldDuringTheLogin_AndOnlyThen(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var sessionLock = new TestSessionLock();
        var connection = CreateConnection(version, NewUserName(), httpTest, x => x.SessionLock = sessionLock);
        var heldDuringCalls = new List<(string Path, bool Held)>();
        connection.BeforeCall(call => heldDuringCalls.Add((call.RequestMessage.RequestUri.Segments[^1], sessionLock.IsHeld)));

        await connection.Request("Orders").GetStringAsync();
        await connection.Request("Orders").GetStringAsync();

        Assert.Same(sessionLock, connection.SessionLock);
        Assert.Equal([("Login", true), ("Orders", false), ("Orders", false)], heldDuringCalls);
        Assert.Equal([connection.SessionCacheKey], sessionLock.AcquiredKeys);
        Assert.False(sessionLock.IsHeld);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_SessionStoredByAnotherProcessMeanwhile_SkipsLogin(string version)
    {
        var httpTest = new MockHttp();
        httpTest.RespondWith("{}");
        SLConnection connection = null;
        var otherProcessJar = new SLCookieJar();
        otherProcessJar.AddOrReplace(new SLCookie { Name = "B1SESSION", Value = "other-process" });

        // Simulates the process holding the lock, which stores its session before releasing it
        var sessionLock = new TestSessionLock
        {
            OnAcquiring = _ => connection.DistributedCache.SetStringAsync(connection.SessionCacheKey, otherProcessJar.Serialize())
        };
        connection = CreateConnection(version, NewUserName(), httpTest, x => x.SessionLock = sessionLock);

        await connection.Request("Orders").GetStringAsync();

        httpTest.ShouldNotHaveCalled("*/b1s/v*/Login");
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=other-process").Times(1);
        Assert.False(sessionLock.IsHeld);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_ExpiredSessionReplacedByAnotherProcessMeanwhile_SkipsLogin(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "first" });
        httpTest.ForCallsTo("*/b1s/v*/Orders")
            .With(call => call.Headers.Any(x => x.Key == "Cookie" && x.Value.Contains("B1SESSION=first")))
            .RespondWith(UnauthorizedResponse, 401);
        httpTest.RespondWith("{}");
        SLConnection connection = null;
        var otherProcessJar = new SLCookieJar();
        otherProcessJar.AddOrReplace(new SLCookie { Name = "B1SESSION", Value = "other-process" });
        var acquisitions = 0;

        // The first acquisition is the one of the initial login. The second simulates another process replacing the session
        var sessionLock = new TestSessionLock
        {
            OnAcquiring = _ => ++acquisitions == 2
                ? connection.DistributedCache.SetStringAsync(connection.SessionCacheKey, otherProcessJar.Serialize())
                : Task.CompletedTask
        };
        connection = CreateConnection(version, NewUserName(), httpTest, x => x.SessionLock = sessionLock);
        connection.RetryDelay = TimeSpan.Zero;

        await connection.Request("Orders").GetStringAsync();

        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(1);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=other-process").Times(1);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_NotAcquired_LogsInWithoutIt(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var sessionLock = new TestSessionLock { Acquires = false };
        var connection = CreateConnection(version, NewUserName(), httpTest, x => x.SessionLock = sessionLock);

        await connection.Request("Orders").GetStringAsync();

        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(1);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=session").Times(1);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_Failure_FailsTheRequestAndFreesTheSession(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var failure = new InvalidOperationException("The lock store is unavailable.");
        var sessionLock = new TestSessionLock { OnAcquiring = _ => Task.FromException(failure) };
        var connection = CreateConnection(version, NewUserName(), httpTest, x => x.SessionLock = sessionLock);
        var reportedErrors = new List<(Exception Exception, string Path)>();
        connection.OnError(call => reportedErrors.Add((call.Exception, call.RequestMessage.RequestUri.AbsolutePath)));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => connection.Request("Orders").GetStringAsync());

        Assert.Same(failure, exception);
        Assert.Empty(httpTest.CallLog);

        // Reported as the failed login it is, to where failures get monitored
        var reported = Assert.Single(reportedErrors);
        Assert.Same(failure, reported.Exception);
        Assert.EndsWith("/Login", reported.Path);
        Assert.False(SessionLoginGate.IsInUse(connection.SessionCacheKey));

        // The next request isn't held up by the failed one
        sessionLock.OnAcquiring = null;
        await connection.Request("Orders").GetStringAsync();
        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(1);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_WaitedForLongerThanTheRequestTimeout_LogsInWithoutIt(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var sessionLock = new TestSessionLock { OnAcquiring = token => Task.Delay(Timeout.Infinite, token) };
        var connection = CreateConnection(version, NewUserName(), httpTest, x =>
        {
            x.SessionLock = sessionLock;
            x.DefaultRequestTimeout = TimeSpan.FromMilliseconds(100);
        });

        await connection.Request("Orders").GetStringAsync();

        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(1);
        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=session").Times(1);
        Assert.False(SessionLoginGate.IsInUse(connection.SessionCacheKey));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_IgnoringItsToken_IsNotWaitedForAndReleasedOnceAcquired(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.RespondWith("{}");
        var granted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionLock = new TestSessionLock { OnAcquiring = _ => granted.Task };
        var connection = CreateConnection(version, NewUserName(), httpTest, x =>
        {
            x.SessionLock = sessionLock;
            x.DefaultRequestTimeout = TimeSpan.FromMilliseconds(100);
        });

        await connection.Request("Orders").GetStringAsync().WaitAsync(TimeSpan.FromSeconds(10));

        httpTest.ShouldHaveCalled("*/b1s/v*/Login").Times(1);

        // The lock is granted after the connection has given up on it, and must not stay held
        granted.SetResult();
        await WaitUntilAsync(() => sessionLock.AcquiredKeys.Count == 1 && !sessionLock.IsHeld);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_FailureToRelease_DoesNotReplaceTheOutcomeOfTheLogin(string version)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/b1s/v*/Login")
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" })
            .RespondWith(UnauthorizedResponse, 401);
        httpTest.RespondWith("{}");
        var sessionLock = new TestSessionLock { OnReleasing = () => throw new InvalidOperationException("The lock store is unavailable.") };
        var connection = CreateConnection(version, NewUserName(), httpTest, x => x.SessionLock = sessionLock);

        await connection.Request("Orders").GetStringAsync();
        var exception = await Assert.ThrowsAsync<SLException>(() => connection.LoginAsync());

        httpTest.ShouldHaveCalled("*/b1s/v*/Orders").WithHeader("Cookie", "B1SESSION=session").Times(1);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, exception.StatusCode);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_CancelledWhileWaiting_ThrowsOperationCanceledException(string version)
    {
        var httpTest = new MockHttp();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionLock = new TestSessionLock
        {
            OnAcquiring = token =>
            {
                waiting.SetResult();
                return Task.Delay(Timeout.Infinite, token);
            }
        };
        var connection = CreateConnection(version, NewUserName(), httpTest, x => x.SessionLock = sessionLock);

        using var cts = new CancellationTokenSource();
        var request = connection.Request("Orders").GetStringAsync(cts.Token);
        await waiting.Task;
        cts.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.Empty(httpTest.CallLog);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task SessionLock_WithSingleSignOn_IsNotUsed(string version)
    {
        var httpTest = new MockHttp();
        httpTest.RespondWith("{}");
        var sessionLock = new TestSessionLock();
        var connection = new SLConnection(new SLConnectionOptions
        {
            ServiceLayerRoot = new Uri($"https://sapserver:50000/b1s/{version}"),
            GetServiceLayerConnectionContext = _ => "B1SESSION=abc123,ROUTEID=.node0",
            HttpMessageHandler = httpTest,
            SessionLock = sessionLock
        });

        await connection.Request("Orders").GetStringAsync();

        Assert.Empty(sessionLock.AcquiredKeys);
    }

    [Fact]
    public void SessionLock_ByDefault_IsNone()
    {
        var connection = CreateConnection("v2", NewUserName(), new MockHttp());

        Assert.Null(connection.SessionLock);
    }

    private static string NewUserName() => $"manager-{Guid.NewGuid():N}";

    /// <summary>
    ///     Creates a connection for the given user. Connections created with the same user share a session, as they
    ///     also share the Service Layer root, the company and the cache.
    /// </summary>
    private static SLConnection CreateConnection(string version, string userName, MockHttp httpTest, Action<SLConnectionOptions> configure = null)
    {
        var options = new SLConnectionOptions
        {
            ServiceLayerRoot = new Uri($"https://sapserver:50000/b1s/{version}"),
            CompanyDB = "CompanyDB",
            UserName = userName,
            Password = "12345",
            HttpMessageHandler = httpTest
        };
        configure?.Invoke(options);
        return new SLConnection(options);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }
    }

    /// <summary>
    ///     An in-process stand-in for the distributed lock of an application.
    /// </summary>
    private sealed class TestSessionLock : ISLSessionLock
    {
        private readonly List<string> _acquiredKeys = [];
        private int _held;

        /// <summary>
        ///     Runs when the lock is requested, before it is granted.
        /// </summary>
        public Func<CancellationToken, Task> OnAcquiring { get; set; }

        /// <summary>
        ///     Whether a request for the lock is granted, as opposed to answered with null.
        /// </summary>
        public bool Acquires { get; set; } = true;

        /// <summary>
        ///     Runs when the lock is released.
        /// </summary>
        public Action OnReleasing { get; set; }

        public bool IsHeld => Volatile.Read(ref _held) > 0;

        public IReadOnlyList<string> AcquiredKeys
        {
            get
            {
                lock (_acquiredKeys)
                {
                    return _acquiredKeys.ToList();
                }
            }
        }

        public async Task<IAsyncDisposable> AcquireAsync(string sessionCacheKey, CancellationToken cancellationToken = default)
        {
            if (OnAcquiring != null)
            {
                await OnAcquiring(cancellationToken);
            }

            if (!Acquires)
            {
                return null;
            }

            lock (_acquiredKeys)
            {
                _acquiredKeys.Add(sessionCacheKey);
            }

            Interlocked.Increment(ref _held);
            return new Handle(this);
        }

        private sealed class Handle(TestSessionLock owner) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Decrement(ref owner._held);
                owner.OnReleasing?.Invoke();
                return ValueTask.CompletedTask;
            }
        }
    }
}
