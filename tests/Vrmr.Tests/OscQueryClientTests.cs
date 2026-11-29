using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace VRMR.Tests
{
    public class OscQueryClientTests
    {
        const int ResponseTimeoutMs = 10000;

        static Task<VrcOscQueryClient.Snapshot> Fetch(int port, int timeoutMs, CancellationToken token)
        {
            // The synchronous client must leave a pool worker free to run the server.
            return Task.Factory.StartNew(() => VrcOscQueryClient.Fetch(IPAddress.Loopback, port, timeoutMs, token),
                TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        static async Task Respond(TcpListener listener, string body, int status, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(ResponseTimeoutMs);
            var token = deadline.Token;
            using var peer = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
            Assert.Equal("GET /avatar HTTP/1.1", await reader.ReadLineAsync(token).ConfigureAwait(false));
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token).ConfigureAwait(false))) { }
            byte[] content = Encoding.UTF8.GetBytes(body);
            byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Test\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, token).ConfigureAwait(false);
            await stream.WriteAsync(content, token).ConfigureAwait(false);
        }

        [Fact]
        public async Task FetchReadsTheAvatarAndNestedParameters()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            const string body = "{\"CONTENTS\":{\"change\":{\"VALUE\":[\"avtr_test\"]},\"name\":{\"VALUE\":[\"人形\"]},\"eyeheight\":{\"VALUE\":[1.6]},\"parameters\":{\"CONTENTS\":{\"test\":{\"FULL_PATH\":\"/avatar/parameters/Test\",\"TYPE\":\"f\",\"VALUE\":[0.75]}}}}}";
            var token = TestContext.Current.CancellationToken;
            var responding = Respond(listener, body, 200, token);
            var fetching = Fetch(port, ResponseTimeoutMs, token);
            await Task.WhenAll(responding, fetching);
            var snapshot = await fetching;
            Assert.Equal("avtr_test", snapshot.AvatarId);
            Assert.Equal("人形", snapshot.AvatarName);
            Assert.Equal(1.6f, snapshot.EyeHeight);
            Assert.Equal(0.75f, snapshot.Params["Test"].Item2);
        }

        [Fact]
        public async Task FetchRejectsHttpErrors()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var token = TestContext.Current.CancellationToken;
            var responding = Respond(listener, "unavailable", 503, token);
            var rejecting = Assert.ThrowsAsync<HttpRequestException>(() => Fetch(port, ResponseTimeoutMs, token));
            await Task.WhenAll(responding, rejecting);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await rejecting).StatusCode);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FetchStopsWhenTheRequestTimesOutOrIsCancelled(bool cancel)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            if (cancel) cancellation.CancelAfter(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Fetch(port, cancel ? 5000 : 100, cancellation.Token));
        }
    }
}
