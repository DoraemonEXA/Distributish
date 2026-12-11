using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Distributish.Storage;

namespace Distributish.Tests;

public sealed class ArtifactInspectionStorageTests
{
    [Fact]
    public async Task S3InspectionPinsTheValidatedETagAndTransfersOnlyRequestedRanges()
    {
        var bytes = InstallerFixtures.ExeWithLargeResourceSection();
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var server = new RangeObjectServer(bytes, digest);
        var destination = new StorageDestination
        {
            Id = Guid.NewGuid(),
            Provider = "custom",
            Endpoint = server.Endpoint,
            Bucket = "fixture-bucket",
            Region = "us-east-1",
            PathStyle = true,
            ProtectedCredentials = string.Empty
        };
        using var bucket = new S3Bucket(destination, "access", "secret");

        var result = await ArtifactInspectionService.InspectBucketAsync(
            "setup.exe", bytes.LongLength, digest, bucket, "artifact.bin", server.ETag, CancellationToken.None);

        Assert.Equal(InstallerInspectionStatus.Detected, result.Status);
        Assert.Equal("2.5.7", result.SuggestedDisplayVersion);
        Assert.True(server.GetRequests > 0);
        Assert.InRange(server.TransferredBytes, 1, 256 * 1024);
        Assert.True(server.TransferredBytes < bytes.LongLength / 10);
        Assert.All(server.IfMatchValues, value => Assert.Equal(server.ETag, value));
    }

    private sealed class RangeObjectServer : IAsyncDisposable
    {
        private readonly byte[] bytes;
        private readonly string digest;
        private readonly HttpListener listener = new();
        private readonly CancellationTokenSource stop = new();
        private readonly Task serving;
        private long transferredBytes;
        private int getRequests;

        internal RangeObjectServer(byte[] bytes, string digest)
        {
            this.bytes = bytes;
            this.digest = digest;
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Endpoint = $"http://127.0.0.1:{port}";
            listener.Prefixes.Add(Endpoint + "/");
            listener.Start();
            serving = ServeAsync();
        }

        internal string Endpoint { get; }
        internal string ETag => "\"fixture-etag\"";
        internal long TransferredBytes => Interlocked.Read(ref transferredBytes);
        internal int GetRequests => Volatile.Read(ref getRequests);
        internal List<string?> IfMatchValues { get; } = [];

        private async Task ServeAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync().WaitAsync(stop.Token);
                    _ = RespondAsync(context);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (HttpListenerException) when (stop.IsCancellationRequested) { }
        }

        private async Task RespondAsync(HttpListenerContext context)
        {
            try
            {
                context.Response.Headers["ETag"] = ETag;
                context.Response.Headers["x-amz-meta-sha256"] = digest;
                if (context.Request.HttpMethod == "HEAD")
                {
                    context.Response.StatusCode = (int)HttpStatusCode.OK;
                    context.Response.ContentLength64 = bytes.LongLength;
                    return;
                }

                Interlocked.Increment(ref getRequests);
                lock (IfMatchValues) IfMatchValues.Add(context.Request.Headers["If-Match"]);
                var range = context.Request.Headers["Range"]
                    ?? throw new InvalidOperationException("Inspection issued an unbounded object read.");
                var limits = range["bytes=".Length..].Split('-');
                var from = long.Parse(limits[0], System.Globalization.CultureInfo.InvariantCulture);
                var to = long.Parse(limits[1], System.Globalization.CultureInfo.InvariantCulture);
                var count = checked((int)(to - from + 1));
                context.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                context.Response.ContentLength64 = count;
                context.Response.Headers["Content-Range"] = $"bytes {from}-{to}/{bytes.LongLength}";
                await context.Response.OutputStream.WriteAsync(bytes.AsMemory((int)from, count), stop.Token);
                Interlocked.Add(ref transferredBytes, count);
            }
            finally
            {
                context.Response.Close();
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Close();
            try { await serving; }
            catch (OperationCanceledException) { }
            stop.Dispose();
        }
    }
}
