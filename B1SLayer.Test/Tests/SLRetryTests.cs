using System.Diagnostics;
using System.Net;

namespace B1SLayer.Test;

/// <summary>
///     Which requests are sent again after which failure, and what the caller gets in the end.
/// </summary>
public class SLRetryTests : TestBase
{
    public SLRetryTests()
    {
        SLConnectionV2.RetryDelay = TimeSpan.Zero;
    }

    public static TheoryData<string, int> Methods => new()
    {
        { "GET", 3 },
        { "POST", 1 },
        { "PATCH", 1 },
        { "PUT", 1 },
        { "DELETE", 1 }
    };

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task ServerError_OnlyRepeatsAQuery(string method, int attempts)
    {
        HttpTest.ForCallsTo("*/Orders*").RespondWith("Gateway timeout", 504);

        var exception = await Assert.ThrowsAsync<SLException>(() => SendAsync(SLConnectionV2.Request("Orders"), method));

        HttpTest.ShouldHaveCalled("*/Orders*").Times(attempts);
        Assert.Equal(HttpStatusCode.GatewayTimeout, exception.StatusCode);
        Assert.True(exception.RequestMayHaveBeenSent);
        Assert.False(exception.IsLoginFailure);
        Assert.Equal(attempts - 1, exception.PreviousFailures.Count);
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task WithRetry_DecidesForTheRequest(string method, int attempts)
    {
        HttpTest.ForCallsTo("*/Orders*").RespondWith("Gateway timeout", 504);

        await Assert.ThrowsAsync<SLException>(() => SendAsync(SLConnectionV2.Request("Orders").WithRetry(), method));
        HttpTest.ShouldHaveCalled("*/Orders*").Times(3);

        // Also over the default of the connection
        SLConnectionV2.RetryWrites = true;
        await Assert.ThrowsAsync<SLException>(() => SendAsync(SLConnectionV2.Request("Orders").WithRetry(false), method));
        HttpTest.ShouldHaveCalled("*/Orders*").Times(4);
        Assert.InRange(attempts, 1, 3);
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task RetryWrites_RepeatsEveryRequest(string method, int attempts)
    {
        HttpTest.ForCallsTo("*/Orders*").RespondWith("Gateway timeout", 504);
        SLConnectionV2.RetryWrites = true;

        await Assert.ThrowsAsync<SLException>(() => SendAsync(SLConnectionV2.Request("Orders"), method));

        HttpTest.ShouldHaveCalled("*/Orders*").Times(3);
        Assert.InRange(attempts, 1, 3);
    }

    [Fact]
    public async Task StatusAddedToTheList_DoesNotRepeatAWrite()
    {
        HttpTest.ForCallsTo("*/Orders").RespondWith("Slow down", 429);
        SLConnectionV2.HttpStatusCodesToRetry.Add((HttpStatusCode)429);

        await Assert.ThrowsAsync<SLException>(() => SLConnectionV2.Request("Orders").PostStringAsync("{}"));
        HttpTest.ShouldHaveCalled("*/Orders").WithVerb(HttpMethod.Post).Times(1);

        await Assert.ThrowsAsync<SLException>(() => SLConnectionV2.Request("Orders").GetStringAsync());
        HttpTest.ShouldHaveCalled("*/Orders").WithVerb(HttpMethod.Get).Times(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredSession_RepeatsAWrite(bool retryTurnedOff)
    {
        HttpTest.ForCallsTo("*/Orders").RespondWith("Unauthorized", 401).RespondWith("{}");
        SLConnectionV2.NumberOfAttempts = 1;
        var request = SLConnectionV2.Request("Orders");

        await (retryTurnedOff ? request.WithRetry(false) : request).PostStringAsync("{}");

        HttpTest.ShouldHaveCalled("*/Orders").Times(2);
        HttpTest.ShouldHaveCalled("*/Login").Times(2);
    }

    [Fact]
    public async Task FailedLogin_IsRetriedForAWriteThatWasNotSentYet()
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/Login").RespondWith("Bad gateway", 502).RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.ForCallsTo("*/Orders").RespondWith("{}");
        var connection = CreateConnection("v2", httpTest);
        connection.RetryDelay = TimeSpan.Zero;

        await connection.Request("Orders").WithRetry(false).PostStringAsync("{}");

        httpTest.ShouldHaveCalled("*/Login").Times(2);
        httpTest.ShouldHaveCalled("*/Orders").Times(1);
    }

    [Theory]
    [InlineData(false, false, 3)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 3)]
    public async Task Batch_IsOnlyRepeatedWhenAllOfItIsAQuery(bool withWrite, bool retryWrites, int attempts)
    {
        HttpTest.ForCallsTo("*/$batch").RespondWith("Bad gateway", 502);
        SLConnectionV2.RetryWrites = retryWrites;
        var requests = new List<SLBatchRequest> { new(HttpMethod.Get, "Items('A')"), new(withWrite ? HttpMethod.Post : HttpMethod.Get, "Items") };

        await Assert.ThrowsAsync<SLException>(() => SLConnectionV2.PostBatchAsync(requests));

        HttpTest.ShouldHaveCalled("*/$batch").Times(attempts);
    }

    [Fact]
    public async Task Batch_ChangedWhileLoggingIn_IsJudgedByWhatWasSent()
    {
        var login = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HttpTest.ForCallsTo("*/$batch").RespondWith("Bad gateway", 502);
        SLConnectionV2.BeforeCall(call => call.IsLogin ? login.Task : Task.CompletedTask);
        var request = new SLBatchRequest(HttpMethod.Get, "Items");

        var batch = SLConnectionV2.PostBatchAsync([request]);
        request.HttpMethod = HttpMethod.Post;
        login.SetResult();

        await Assert.ThrowsAsync<SLException>(() => batch);
        HttpTest.ShouldHaveCalled("*/$batch").Times(1);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(502)]
    public async Task ExceptionOfACallEventHandler_DoesNotRepeatTheRequest(int status)
    {
        HttpTest.ForCallsTo("*/AuditLog").RespondWith("No", status);
        HttpTest.ForCallsTo("*/Orders").RespondWith("{}", 201);
        var auditLog = CreateConnection("v2");
        auditLog.NumberOfAttempts = 1;
        SLConnectionV2.AfterCall(call => call.IsLogin ? Task.CompletedTask : auditLog.Request("AuditLog").GetStringAsync());

        var exception = await Assert.ThrowsAsync<SLException>(() => SLConnectionV2.Request("Orders").WithRetry().PostStringAsync("{}"));

        // The order was added. What failed is what the handler did afterwards
        Assert.Equal(status, (int)exception.StatusCode.Value);
        HttpTest.ShouldHaveCalled("*/Orders").Times(1);
    }

    [Fact]
    public async Task LastFailure_IsThrownWithTheEarlierOnesInOrder()
    {
        HttpTest.ForCallsTo("*/Orders")
            .RespondWith("Bad gateway", 502)
            .RespondWith("Bad gateway", 502)
            .RespondWith("{\"error\":{\"code\":\"-5\",\"message\":\"Invalid value\"}}", 400);

        var exception = await Assert.ThrowsAsync<SLException>(() => SLConnectionV2.Request("Orders").GetStringAsync());

        Assert.Equal("-5", exception.ErrorDetails.Code);
        Assert.Equal([HttpStatusCode.BadGateway, HttpStatusCode.BadGateway], exception.PreviousFailures.Cast<SLException>().Select(x => x.StatusCode.Value));
    }

    [Fact]
    public async Task TimeoutAfterAnotherFailure_IsStillATimeout()
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        httpTest.ForCallsTo("*/Orders").RespondWith("Bad gateway", 502).SimulateException(new OperationCanceledException());
        var connection = CreateConnection("v2", httpTest);
        connection.RetryDelay = TimeSpan.Zero;

        var exception = await Assert.ThrowsAsync<SLTimeoutException>(() => connection.Request("Orders").GetStringAsync());

        Assert.False(exception.IsLoginFailure);
        Assert.Equal(HttpStatusCode.BadGateway, Assert.IsType<SLException>(Assert.Single(exception.PreviousFailures)).StatusCode);
    }

    [Theory]
    [InlineData(401, 1, 2, 1)]
    [InlineData(502, 1, 2, 1)]
    [InlineData(502, 2, 3, 2)]
    public async Task ReloginThatKeepsFailing_EndsTheRequestWithIt(int status, int numberOfAttempts, int logins, int previousFailures)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo("*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "expired" }).RespondWith("No", status);
        httpTest.ForCallsTo("*/Orders").RespondWith("Unauthorized", 401);
        var connection = CreateConnection("v2", httpTest);
        connection.RetryDelay = TimeSpan.Zero;
        connection.NumberOfAttempts = numberOfAttempts;

        var exception = await Assert.ThrowsAsync<SLException>(() => connection.Request("Orders").PostStringAsync("{}"));

        Assert.Equal(status, (int)exception.StatusCode.Value);
        Assert.True(exception.IsLoginFailure);
        Assert.True(exception.RequestMayHaveBeenSent);
        Assert.Equal(previousFailures, exception.PreviousFailures.Count);
        Assert.Equal(HttpStatusCode.Unauthorized, Assert.IsType<SLException>(exception.PreviousFailures[0]).StatusCode);
        Assert.All(exception.PreviousFailures, x => Assert.True(((SLException)x).RequestMayHaveBeenSent));
        httpTest.ShouldHaveCalled("*/Login").Times(logins);
        httpTest.ShouldHaveCalled("*/Orders").Times(1);
    }

    [Theory]
    [InlineData("*/Login")]
    [InlineData("*/Orders")]
    public async Task LastFailure_IsNotFollowedByTheRetryDelay(string failingUrl)
    {
        var httpTest = new MockHttp();
        httpTest.ForCallsTo(failingUrl).RespondWith("Bad gateway", 502);
        httpTest.ForCallsTo("*/Login").RespondWithJson(LoginResponse, cookies: new { B1SESSION = "session" });
        var connection = CreateConnection("v2", httpTest);
        connection.NumberOfAttempts = 1;
        connection.RetryDelay = TimeSpan.FromMinutes(1);
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAsync<SLException>(() => connection.Request("Orders").GetStringAsync());

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30));
    }

    private static Task SendAsync(SLRequest request, string method) => method switch
    {
        "GET" => request.GetStringAsync(),
        "POST" => request.PostStringAsync("{}"),
        "PATCH" => request.PatchStringAsync("{}"),
        "PUT" => request.PutStringAsync("{}"),
        "DELETE" => request.DeleteAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };
}
