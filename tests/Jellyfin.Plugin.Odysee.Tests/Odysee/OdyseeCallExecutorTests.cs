using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Odysee;

/// <summary>ADR-001 §5 / V3: single retry, circuit breaker, typed errors without secrets.</summary>
public class OdyseeCallExecutorTests
{
    private static OdyseeCallExecutor Create(FixedTimeProvider time, out int delays, PluginMetrics? metrics = null, RecentErrors? recent = null)
    {
        delays = 0;
        return new OdyseeCallExecutor(OdyseeCapability.Catalog, time, NullLogger.Instance, metrics, recent, _ => Task.CompletedTask);
    }

    private static Task<int> Fails(OdyseeCallExecutor executor, Func<Exception> failure, bool retryable, out int[] attempts)
    {
        var counter = new int[1];
        attempts = counter;
        Func<CancellationToken, Task<int>> call = _ =>
        {
            counter[0]++;
            throw failure();
        };
        return executor.ExecuteAsync("claim_search", retryable, call, CancellationToken.None);
    }

    [Fact]
    public async Task TransientFailure_IsRetriedExactlyOnce_ThenSucceeds()
    {
        var delays = 0;
        var executor = new OdyseeCallExecutor(OdyseeCapability.Catalog, new FixedTimeProvider(Claims.Now), NullLogger.Instance, null, null, _ =>
        {
            delays++;
            return Task.CompletedTask;
        });
        var calls = 0;
        Func<CancellationToken, Task<int>> call = _ =>
        {
            calls++;
            return calls == 1 ? throw new HttpRequestException("boom") : Task.FromResult(7);
        };
        var result = await executor.ExecuteAsync("claim_search", true, call, CancellationToken.None);
        Assert.Equal(7, result);
        Assert.Equal(2, calls);
        Assert.Equal(1, delays);
    }

    [Fact]
    public async Task TransientFailure_TwiceInARow_ThrowsAfterTwoAttempts()
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => new HttpRequestException("x"), true, out var attempts));
        Assert.Equal(OdyseeApiErrorKind.Transport, ex.Kind);
    }

    [Fact]
    public async Task Retry_HappensOnceOnly()
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        var task = Fails(executor, () => new HttpRequestException("x"), true, out var attempts);
        await Assert.ThrowsAsync<OdyseeApiException>(() => task);
        Assert.Equal(2, attempts[0]);
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task Gateway5xx_IsRetried(int status)
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        var task = Fails(executor, () => OdyseeHttpErrors.Status("claim_search", status), true, out var attempts);
        await Assert.ThrowsAsync<OdyseeApiException>(() => task);
        Assert.Equal(2, attempts[0]);
    }

    [Fact]
    public async Task JsonRpcEof_IsRetried_OtherRpcErrorsAreNot()
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        var eof = Fails(executor, () => OdyseeHttpErrors.JsonRpc("claim_search", -32603, "rpc call resolve() on http://lbrynet-b-33: EOF"), true, out var eofAttempts);
        await Assert.ThrowsAsync<OdyseeApiException>(() => eof);
        Assert.Equal(2, eofAttempts[0]);

        var other = Fails(executor, () => OdyseeHttpErrors.JsonRpc("claim_search", -32500, "invalid params"), true, out var otherAttempts);
        await Assert.ThrowsAsync<OdyseeApiException>(() => other);
        Assert.Equal(1, otherAttempts[0]);
    }

    [Fact]
    public async Task RateLimited_IsNeverRetried()
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        var task = Fails(executor, () => OdyseeHttpErrors.RateLimited("claim_search", TimeSpan.FromSeconds(30)), true, out var attempts);
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => task);
        Assert.Equal(1, attempts[0]);
        Assert.Equal(TimeSpan.FromSeconds(30), ex.RetryAfter);
    }

    [Fact]
    public async Task RateLimited_FreezesTheCapabilityUntilRetryAfter_ThenAllowsAProbe()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var executor = Create(time, out _);
        await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => OdyseeHttpErrors.RateLimited("claim_search", TimeSpan.FromSeconds(30)), true, out _));
        Assert.True(executor.IsOpen);

        var calls = 0;
        Func<CancellationToken, Task<int>> ok = _ =>
        {
            calls++;
            return Task.FromResult(1);
        };
        time.Now = Claims.Now.AddSeconds(29);
        var frozen = await Assert.ThrowsAsync<OdyseeApiException>(() => executor.ExecuteAsync("claim_search", true, ok, CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.CircuitOpen, frozen.Kind);
        Assert.Equal(0, calls);

        time.Now = Claims.Now.AddSeconds(31);
        Assert.Equal(1, await executor.ExecuteAsync("claim_search", true, ok, CancellationToken.None));
        Assert.Equal(1, calls);
        Assert.False(executor.IsOpen);
    }

    [Fact]
    public async Task RateLimited_WithoutRetryAfter_FreezesForDefault120Seconds()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var executor = Create(time, out _);
        await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(
            executor,
            () => new OdyseeApiException(OdyseeApiErrorKind.RateLimited, "x"),
            true,
            out _));

        var calls = 0;
        Func<CancellationToken, Task<int>> ok = _ =>
        {
            calls++;
            return Task.FromResult(1);
        };
        time.Now = Claims.Now.AddSeconds(119);
        await Assert.ThrowsAsync<OdyseeApiException>(() => executor.ExecuteAsync("claim_search", true, ok, CancellationToken.None));
        Assert.Equal(0, calls);
        time.Now = Claims.Now.AddSeconds(121);
        await executor.ExecuteAsync("claim_search", true, ok, CancellationToken.None);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task NonRetryableCall_IsNeverRetried()
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        var task = Fails(executor, () => new HttpRequestException("x"), false, out var attempts);
        await Assert.ThrowsAsync<OdyseeApiException>(() => task);
        Assert.Equal(1, attempts[0]);
    }

    [Fact]
    public async Task Timeout_IsTyped_AndNotRetried()
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        var task = Fails(executor, () => new TaskCanceledException("t"), true, out var attempts);
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => task);
        Assert.Equal(OdyseeApiErrorKind.Timeout, ex.Kind);
        Assert.Equal(1, attempts[0]);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesUnwrapped_AndDoesNotCount()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var executor = Create(time, out _);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        for (var i = 0; i < 10; i++)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync<int>("claim_search", true, t => throw new OperationCanceledException(t), cts.Token));
        }

        Assert.False(executor.IsOpen);
    }

    [Fact]
    public async Task Circuit_OpensAfterFiveConsecutiveFailures_ThenRejectsWithoutCalling()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var executor = Create(time, out _);
        for (var i = 0; i < OdyseeCallExecutor.FailureThreshold; i++)
        {
            await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => new HttpRequestException("x"), false, out _));
        }

        Assert.True(executor.IsOpen);
        var called = false;
        Func<CancellationToken, Task<int>> call = _ =>
        {
            called = true;
            return Task.FromResult(1);
        };
        var ex = await Assert.ThrowsAsync<OdyseeApiException>(() => executor.ExecuteAsync("claim_search", true, call, CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.CircuitOpen, ex.Kind);
        Assert.False(called);
    }

    [Fact]
    public async Task OpenCircuit_IsVisibleInDiagnostics()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var recent = new RecentErrors(time);
        var executor = Create(time, out _, null, recent);
        for (var i = 0; i < OdyseeCallExecutor.FailureThreshold; i++)
        {
            await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => new HttpRequestException("x"), false, out _));
        }

        var before = recent.Snapshot().Count;
        await Assert.ThrowsAsync<OdyseeApiException>(() => executor.ExecuteAsync("claim_search", true, _ => Task.FromResult(1), CancellationToken.None));
        Assert.Equal(before + 1, recent.Snapshot().Count);
        Assert.Contains(recent.Snapshot(), e => e.Kind == "CircuitOpen");
    }

    [Fact]
    public async Task Circuit_ClosesAfterASuccessfulProbe_AndReopensAfterAFailedOne()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var executor = Create(time, out _);
        for (var i = 0; i < OdyseeCallExecutor.FailureThreshold; i++)
        {
            await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => new HttpRequestException("x"), false, out _));
        }

        time.Now += OdyseeCallExecutor.OpenDuration - TimeSpan.FromSeconds(1);
        await Assert.ThrowsAsync<OdyseeApiException>(() => executor.ExecuteAsync("claim_search", true, _ => Task.FromResult(1), CancellationToken.None));

        time.Now += TimeSpan.FromSeconds(2);
        await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => new HttpRequestException("x"), false, out _));
        Assert.True(executor.IsOpen); // the trial failed: reopened for 60 s
        await Assert.ThrowsAsync<OdyseeApiException>(() => executor.ExecuteAsync("claim_search", true, _ => Task.FromResult(1), CancellationToken.None));

        time.Now += OdyseeCallExecutor.OpenDuration + TimeSpan.FromSeconds(1);
        Assert.Equal(1, await executor.ExecuteAsync("claim_search", true, _ => Task.FromResult(1), CancellationToken.None));
        Assert.False(executor.IsOpen);
    }

    [Fact]
    public async Task Circuit_AllowsOnlyOneProbeAtATime()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var executor = Create(time, out _);
        for (var i = 0; i < OdyseeCallExecutor.FailureThreshold; i++)
        {
            await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => new HttpRequestException("x"), false, out _));
        }

        time.Now += OdyseeCallExecutor.OpenDuration + TimeSpan.FromSeconds(1);
        var gate = new TaskCompletionSource<int>();
        var probe = executor.ExecuteAsync("claim_search", true, _ => gate.Task, CancellationToken.None);
        var second = await Assert.ThrowsAsync<OdyseeApiException>(() => executor.ExecuteAsync("claim_search", true, _ => Task.FromResult(2), CancellationToken.None));
        Assert.Equal(OdyseeApiErrorKind.CircuitOpen, second.Kind);
        gate.SetResult(1);
        Assert.Equal(1, await probe);
    }

    [Fact]
    public async Task Success_ResetsTheFailureCount()
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < OdyseeCallExecutor.FailureThreshold - 1; i++)
            {
                await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => new HttpRequestException("x"), false, out _));
            }

            await executor.ExecuteAsync("claim_search", true, _ => Task.FromResult(1), CancellationToken.None);
        }

        Assert.False(executor.IsOpen);
    }

    [Fact]
    public async Task ApplicationRefusals_Other_Than_429_DoNotOpenTheCircuit()
    {
        var executor = Create(new FixedTimeProvider(Claims.Now), out _);
        for (var i = 0; i < OdyseeCallExecutor.FailureThreshold * 2; i++)
        {
            await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => OdyseeHttpErrors.Status("claim_search", 404), false, out _));
        }

        Assert.False(executor.IsOpen);
    }

    [Fact]
    public async Task Failures_FeedDiagnostics_WithoutSecrets()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var metrics = new PluginMetrics(time);
        var recent = new RecentErrors(time);
        var executor = Create(time, out _, metrics, recent);

        await Assert.ThrowsAsync<OdyseeApiException>(() => Fails(executor, () => OdyseeHttpErrors.JsonRpc("claim_search", -32603, "EOF on http://lbrynet-b-33.internal:5279"), false, out _));

        var snapshot = metrics.Snapshot();
        Assert.NotNull(snapshot);
        var error = Assert.Single(recent.Snapshot());
        Assert.Equal("JsonRpc -32603", error.Kind);
        Assert.DoesNotContain("lbrynet", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Messages_NeverCarryUrlsOrRpcText()
    {
        var rpc = OdyseeHttpErrors.JsonRpc("claim_search", -32603, "rpc call on http://lbrynet-b-33.internal: EOF");
        Assert.Equal("claim_search: JSON-RPC -32603", rpc.Message);
        Assert.True(rpc.IsTransient);
        Assert.Equal("claim_search: HTTP 503", OdyseeHttpErrors.Status("claim_search", 503).Message);
        using var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.Equal(OdyseeHttpErrors.DefaultRetryAfter, OdyseeHttpErrors.FromResponse("rss.head", tooMany, Claims.Now).RetryAfter);
        tooMany.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
        Assert.Equal(TimeSpan.FromSeconds(45), OdyseeHttpErrors.FromResponse("rss.head", tooMany, Claims.Now).RetryAfter);
    }
}
