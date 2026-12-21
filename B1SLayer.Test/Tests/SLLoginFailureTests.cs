using System.Net;

namespace B1SLayer.Test;

/// <summary>
///     What becomes of a failed login for the callers waiting for it, and for the request that needed it.
/// </summary>
public class SLLoginFailureTests
{
    private const string Refusal = "{\"error\":{\"code\":\"-304\",\"message\":{\"value\":\"Fail to login\"}}}";
    private const string SamlFailure = "{\"error\":{\"code\":\"299\",\"message\":\"SAML Login Failed\"}}";
    private const string Unauthorized = "{\"error\":{\"message\":{\"value\":\"Invalid session\"}}}";

    private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MockHttp _httpTest = new();
    private readonly string _userName = $"manager-{Guid.NewGuid():N}";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedLogin_FailsEveryCallerWaitingForIt(bool sameConnection)
    {
        Login.RespondWith(Refusal, 401);
        var connections = sameConnection ? Enumerable.Repeat(CreateConnection(), 5) : Enumerable.Range(0, 5).Select(_ => CreateConnection()).ToList();

        var exceptions = await FailWhileWaitingAsync(connections);

        Assert.Single(_httpTest.CallLog);
        Assert.Equal(5, exceptions.Distinct().Count());
        Assert.Equal(5, exceptions.Select(x => x.ErrorDetails).Distinct().Count());
        Assert.All(exceptions,
            x =>
            {
                Assert.Equal(HttpStatusCode.Unauthorized, x.StatusCode);
                Assert.Equal("Fail to login", x.Message);
                Assert.Equal("-304", x.ErrorDetails.Code);
                Assert.Equal(Refusal, x.ResponseContent);
                Assert.True(x.IsLoginFailure);
                Assert.False(x.RequestMayHaveBeenSent);
                Assert.Empty(x.PreviousFailures);
            });
        Assert.False(SessionLoginGate.IsInUse(CreateConnection().SessionCacheKey));
    }

    [Fact]
    public async Task TransientLoginFailure_IsRetriedOnceForAllCallersWaitingForIt()
    {
        // The Service Layer answers some concurrent logins like this, although the credentials are right
        Login.RespondWith(SamlFailure, 500).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        _httpTest.RespondWith("{}");
        var connections = Enumerable.Range(0, 5).Select(_ => CreateConnection()).ToList();

        var requests = connections.Select(x => x.Request("Orders").GetStringAsync()).ToList();
        _answer.SetResult();
        await Task.WhenAll(requests);

        _httpTest.ShouldHaveCalled("*/Login").Times(2);
        _httpTest.ShouldHaveCalled("*/Orders").Times(5);
    }

    [Fact]
    public async Task LoginFailure_CountsAsAnAttemptOfEachCaller()
    {
        Login.RespondWith(SamlFailure, 500);
        var impatient = CreateConnection(x => x.NumberOfAttempts = 1);
        var patient = CreateConnection(x => x.NumberOfAttempts = 3);

        var exceptions = await FailWhileWaitingAsync([patient, impatient]);

        _httpTest.ShouldHaveCalled("*/Login").Times(3);
        Assert.Equal(2, exceptions[0].PreviousFailures.Count);
        Assert.Empty(exceptions[1].PreviousFailures);
    }

    [Fact]
    public async Task LoginThatCannotReachTheServer_FailsEveryCallerWaitingForIt()
    {
        Login.SimulateException(new HttpRequestException("Connection refused"));
        var connection = CreateConnection();

        var requests = Enumerable.Range(0, 5).Select(_ => connection.Request("Orders").GetStringAsync()).ToList();
        _answer.SetResult();

        var exceptions = new List<HttpRequestException>();

        foreach (var request in requests)
        {
            exceptions.Add(await Assert.ThrowsAsync<HttpRequestException>(() => request));
        }

        Assert.Single(_httpTest.CallLog);
        Assert.Equal(5, exceptions.Distinct().Count());
        Assert.All(exceptions, x => Assert.Equal("Connection refused", x.Message));
    }

    [Fact]
    public async Task CallerComingAfterTheFailure_LogsIn()
    {
        Login.RespondWith(Refusal, 401).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        _httpTest.RespondWith("{}");
        var connection = CreateConnection();
        await FailWhileWaitingAsync([connection]);

        await connection.Request("Orders").GetStringAsync();

        _httpTest.ShouldHaveCalled("*/Login").Times(2);
    }

    [Fact]
    public async Task CallerComingWhileTheSessionLockIsReleased_LogsIn()
    {
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Login.RespondWith(Refusal, 401).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        _httpTest.RespondWith("{}");
        var first = CreateConnection(x => x.SessionLock = new SlowlyReleasedLock(releasing, released.Task));
        _answer.SetResult();
        var failing = first.Request("Orders").GetStringAsync();
        await releasing.Task;

        // The login is over by now, only its turn isn't
        var late = CreateConnection().Request("Orders").GetStringAsync();
        released.SetResult();

        await Assert.ThrowsAsync<SLException>(() => failing);
        await late;
        _httpTest.ShouldHaveCalled("*/Login").Times(2);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("language")]
    [InlineData("transport")]
    [InlineData("certificates")]
    public async Task LoginFailure_IsNotSharedWithAConnectionThatWouldLogInDifferently(string difference)
    {
        Login.RespondWith(Refusal, 401);
        var otherHttpTest = new MockHttp();
        otherHttpTest.ForCallsTo("*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        otherHttpTest.RespondWith("{}");
        var first = CreateConnection();
        var second = CreateConnection(x =>
        {
            switch (difference)
            {
                case "password":
                    x.Password = "the new one";
                    break;
                case "language":
                    x.Language = 3;
                    break;
                case "transport":
                    x.HttpMessageHandler = otherHttpTest;
                    break;
                default:
                    x.ValidateServerCertificate = true;
                    break;
            }
        });

        var failing = first.Request("Orders").GetStringAsync();
        var other = second.Request("Orders").GetStringAsync();
        _answer.SetResult();

        await Assert.ThrowsAsync<SLException>(() => failing);

        if (difference == "transport")
        {
            await other;
        }
        else
        {
            await Assert.ThrowsAsync<SLException>(() => other);
            _httpTest.ShouldHaveCalled("*/Login").Times(2);
        }
    }

    [Fact]
    public async Task LoginFailure_IsStillSharedAfterAnUnrelatedLoginInBetween()
    {
        Login.RespondWith(Refusal, 401);
        var first = CreateConnection();
        var unrelated = CreateConnection(x => x.Password = "another one");
        var last = CreateConnection();

        await FailWhileWaitingAsync([first, unrelated, last]);

        _httpTest.ShouldHaveCalled("*/Login").Times(2);
    }

    [Theory]
    [InlineData(400, true)]
    [InlineData(300, true)]
    [InlineData(5000, false)]
    [InlineData(-1, false)]
    public async Task LoginTimeout_IsOnlySharedWithACallerThatWouldNotHaveWaitedLonger(int otherTimeout, bool isShared)
    {
        _answer.SetResult();
        Login.WithDelay(TimeSpan.FromSeconds(1)).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        _httpTest.RespondWith("{}");
        var errors = new List<Exception>();
        var first = CreateConnection(x => x.LoginTimeout = TimeSpan.FromMilliseconds(400));
        var second = CreateConnection(x => x.LoginTimeout = TimeSpan.FromMilliseconds(otherTimeout)).OnError(x => errors.Add(x.Exception));

        // The second one comes halfway, so its own wait would only be over after the first login has timed out
        var failing = first.Request("Orders").GetStringAsync();
        await Task.Delay(200);
        var other = second.Request("Orders").GetStringAsync();

        Assert.True((await Assert.ThrowsAsync<SLTimeoutException>(() => failing)).IsLoginFailure);

        if (isShared)
        {
            var exception = await Assert.ThrowsAsync<SLTimeoutException>(() => other);
            Assert.True(exception.IsLoginFailure);
            Assert.EndsWith("/Login", exception.Message, StringComparison.Ordinal);
        }
        else
        {
            await other;
        }

        // A wait of its own that had run out would have been reported
        Assert.Empty(errors);
        _httpTest.ShouldHaveCalled("*/Login").Times(isShared ? 1 : 2);
    }

    [Fact]
    public async Task CancelledLogin_LetsTheNextCallerLogInForTheOthers()
    {
        Login.RespondWith(Refusal, 401);
        using var cts = new CancellationTokenSource();
        var connections = Enumerable.Range(0, 4).Select(_ => CreateConnection()).ToList();
        connections[0].BeforeCall(_ => cts.Cancel());

        var cancelled = connections[0].Request("Orders").GetStringAsync(cts.Token);
        var requests = connections.Skip(1).Select(x => x.Request("Orders").GetStringAsync()).ToList();
        _answer.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        foreach (var request in requests)
        {
            await Assert.ThrowsAsync<SLException>(() => request);
        }

        // Only the second one reached the server, and failed for the two behind it
        Assert.Single(_httpTest.CallLog);
    }

    [Fact]
    public async Task ExplicitLogin_SharesItsFailureButNeverTakesOneOver()
    {
        Login.RespondWith(Refusal, 401);
        var connection = CreateConnection();

        var first = connection.LoginAsync();
        var second = connection.LoginAsync();
        var request = connection.Request("Orders").GetStringAsync();
        _answer.SetResult();

        Assert.True((await Assert.ThrowsAsync<SLException>(() => first)).IsLoginFailure);
        await Assert.ThrowsAsync<SLException>(() => second);
        Assert.False((await Assert.ThrowsAsync<SLException>(() => request)).RequestMayHaveBeenSent);
        _httpTest.ShouldHaveCalled("*/Login").Times(2);
    }

    [Fact]
    public async Task ExceptionOfACallEventHandler_StaysWithItsConnection()
    {
        Login.RespondWith(Refusal, 401);
        var first = CreateConnection().AfterCall(_ => throw new HttpRequestException("The log server is down"));
        var second = CreateConnection();

        var failing = first.Request("Orders").GetStringAsync();
        var other = second.Request("Orders").GetStringAsync();
        _answer.SetResult();

        Assert.Equal("The log server is down", (await Assert.ThrowsAsync<HttpRequestException>(() => failing)).Message);
        Assert.Equal("Fail to login", (await Assert.ThrowsAsync<SLException>(() => other)).Message);
        Assert.Single(_httpTest.CallLog);
    }

    [Fact]
    public async Task LoginFailure_TellsEachCallerWhetherItsOwnRequestWasSent()
    {
        _answer.SetResult();
        var refusals = new MockHttp();
        refusals.ForCallsTo("*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "expired" }).RespondWith(Refusal, 401);
        refusals.ForCallsTo("*/Orders").RespondWith(Unauthorized, 401);
        var expired = CreateConnection(x => x.HttpMessageHandler = refusals);
        var relogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedRelogin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await expired.LoginAsync();
        expired.BeforeCall(async call =>
        {
            if (call.IsLogin)
            {
                reachedRelogin.TrySetResult();
                await relogin.Task;
            }
        });

        var sent = expired.Request("Orders").PostStringAsync("{}");
        await reachedRelogin.Task;
        await expired.InvalidateSessionCacheAsync();
        var notSent = expired.Request("Orders").PostStringAsync("{}");
        relogin.SetResult();

        var sentException = await Assert.ThrowsAsync<SLException>(() => sent);
        var notSentException = await Assert.ThrowsAsync<SLException>(() => notSent);
        refusals.ShouldHaveCalled("*/Login").Times(2);
        Assert.True(sentException.IsLoginFailure);
        Assert.True(sentException.RequestMayHaveBeenSent);
        Assert.Equal("Invalid session", Assert.Single(sentException.PreviousFailures).Message);
        Assert.True(notSentException.IsLoginFailure);
        Assert.False(notSentException.RequestMayHaveBeenSent);
        Assert.Empty(notSentException.PreviousFailures);
    }

    [Fact]
    public async Task WaitForALogin_TimedOut_IsReportedAsAFailedLogin()
    {
        Login.RespondWith(Refusal, 401);
        var calls = new List<SLCallContext>();
        var first = CreateConnection();
        var second = CreateConnection(x => x.LoginTimeout = TimeSpan.FromMilliseconds(50)).OnError(calls.Add);
        var failing = first.Request("Orders").GetStringAsync();

        var exception = await Assert.ThrowsAsync<SLTimeoutException>(() => second.Request("Orders").GetStringAsync());

        _answer.SetResult();
        await Assert.ThrowsAsync<SLException>(() => failing);
        var call = Assert.Single(calls);
        Assert.True(call.IsLogin);
        Assert.Same(exception, call.Exception);
        Assert.Null(call.ResponseMessage);
        Assert.Single(_httpTest.CallLog);
        Assert.False(SessionLoginGate.IsInUse(first.SessionCacheKey));
    }

    [Fact]
    public async Task LoginTimeout_FallsBackToTheDefaultRequestTimeoutAndNotToTheOneOfTheRequest()
    {
        _answer.SetResult();
        Login.WithDelay(TimeSpan.FromMilliseconds(300)).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        _httpTest.RespondWith("{}");
        var connection = CreateConnection();

        connection.DefaultRequestTimeout = TimeSpan.FromMilliseconds(50);
        await Assert.ThrowsAsync<SLTimeoutException>(() => connection.Request("Orders").WithTimeout(30).GetStringAsync());

        connection.LoginTimeout = TimeSpan.FromSeconds(30);
        await connection.Request("Orders").GetStringAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void LoginTimeout_OutOfRange_IsRefused(int milliseconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateConnection(x => x.LoginTimeout = TimeSpan.FromMilliseconds(milliseconds)));

    [Fact]
    public async Task CallEvents_TellLoginsAndTheirAttempts()
    {
        _answer.SetResult();
        Login
            .RespondWith("Bad gateway", 502)
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session1" })
            .RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session2" });
        _httpTest.ForCallsTo("*/Orders").RespondWith(Unauthorized, 401).RespondWith("{}");
        var calls = new List<(bool IsLogin, int AttemptNumber)>();
        var connection = CreateConnection().AfterCall(x => calls.Add((x.IsLogin, x.AttemptNumber)));

        await connection.Request("Orders").GetStringAsync();

        Assert.Equal([(true, 1), (true, 2), (false, 2), (true, 2), (false, 3)], calls);
    }

    private static SLLoginResponse LoginResponse { get; } = new() { SessionId = "00000000-0000-0000-0000-000000000000", Version = "1000000", SessionTimeout = 30 };

    private MockHttpSetup Login => field ??= _httpTest.ForCallsTo("*/Login");

    /// <summary>
    ///     Creates a connection whose logins are only sent once <see cref="_answer" /> is set. A request runs up to the
    ///     wait for its login before its task is returned, so all those started until then wait for the first one.
    /// </summary>
    private SLConnection CreateConnection(Action<SLConnectionOptions> configure = null)
    {
        var options = new SLConnectionOptions
        {
            ServiceLayerRoot = new Uri("https://sapserver:50000/b1s/v2"),
            CompanyDB = "CompanyDB",
            UserName = _userName,
            Password = "12345",
            RetryDelay = TimeSpan.Zero,
            HttpMessageHandler = _httpTest
        };
        configure?.Invoke(options);
        return new SLConnection(options).BeforeCall(call => call.IsLogin ? _answer.Task : Task.CompletedTask);
    }

    private async Task<List<SLException>> FailWhileWaitingAsync(IEnumerable<SLConnection> connections)
    {
        var requests = connections.Select(x => x.Request("Orders").GetStringAsync()).ToList();
        _answer.SetResult();
        var exceptions = new List<SLException>();

        foreach (var request in requests)
        {
            exceptions.Add(await Assert.ThrowsAsync<SLException>(() => request));
        }

        return exceptions;
    }

    private sealed class SlowlyReleasedLock(TaskCompletionSource releasing, Task released) : ISLSessionLock, IAsyncDisposable
    {
        public Task<IAsyncDisposable> AcquireAsync(string sessionCacheKey, CancellationToken cancellationToken = default) => Task.FromResult<IAsyncDisposable>(this);

        public async ValueTask DisposeAsync()
        {
            releasing.TrySetResult();
            await released;
        }
    }
}
