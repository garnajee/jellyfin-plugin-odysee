using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Odysee;

public class OdyseeRequestThrottleTests
{
    [Fact]
    public async Task Throttle_LimitsConcurrency()
    {
        using var throttle = new OdyseeRequestThrottle(2);
        var inFlight = 0;
        var maxSeen = 0;
        var gate = new TaskCompletionSource();
        using var inner = new FakeAsyncHandler(async () =>
        {
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxSeen, now);
            await gate.Task;
            Interlocked.Decrement(ref inFlight);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var handler = new OdyseeThrottleHandler(throttle) { InnerHandler = inner };
        using var http = new HttpClient(handler);
        var tasks = Enumerable.Range(0, 5).Select(_ => http.GetAsync(new Uri("https://example.invalid/"))).ToArray();
        await Task.Delay(100);
        Assert.Equal(2, maxSeen);
        gate.SetResult();
        await Task.WhenAll(tasks);
        Assert.Equal(2, maxSeen);
        Assert.Equal(2, throttle.CurrentCount);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private sealed class FakeAsyncHandler : HttpMessageHandler
    {
        private readonly Func<Task<HttpResponseMessage>> _responder;

        public FakeAsyncHandler(Func<Task<HttpResponseMessage>> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _responder();
    }
}
