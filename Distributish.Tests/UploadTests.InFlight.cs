using System.Net;
using System.Net.Http.Headers;
using Distributish.Storage;

namespace Distributish.Tests;

public sealed partial class UploadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaintenanceDuringAPartiallyWrittenPatchRespectsTheWriterAndAnyCancellation(bool cancel)
    {
        // Keep the real file mtime near the simulated time at the first write.
        var clock = new UploadClock(DateTimeOffset.UtcNow.AddHours(-24).AddMinutes(1));
        await using var host = WithoutAutomaticMaintenance(clock);
        using var ci = Client(host);
        var draft = await CreateDraft(ci);
        var bytes = new byte[4 * 1024 * 1024];
        Random.Shared.NextBytes(bytes);
        var upload = await Reserve(ci, draft.Id, bytes);
        await InitializeTus(ci, draft.Id, upload, bytes);
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1));

        using var body = new PausedPatch(bytes);
        using var request = new HttpRequestMessage(HttpMethod.Patch, upload.UploadUrl) { Content = body };
        request.Headers.Add("Tus-Resumable", "1.0.0");
        request.Headers.Add("Upload-Offset", "0");
        var sending = ci.SendAsync(request);
        Task maintenance;
        var payload = Path.Combine(root, "uploads", upload.Id);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(payload) || new FileInfo(payload).Length == 0)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(upload, await Reserve(ci, draft.Id, bytes));
            if (cancel)
            {
                using var cancelled = await ci.DeleteAsync(upload.StatusPath);
                cancelled.EnsureSuccessStatusCode();
            }
            clock.Advance(TimeSpan.FromMinutes(2));
            maintenance = RunMaintenance(host);
        }
        finally
        {
            body.Release();
        }
        using var append = await sending;
        await maintenance;
        await RunMaintenance(host);

        if (cancel)
        {
            await AwaitState(ci, upload, UploadStatuses.Cancelled);
            Assert.Null((await GetDraft(ci, draft.Id)).CurrentArtifact);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "uploads"), upload.Id + "*"));
        }
        else
        {
            Assert.Equal(HttpStatusCode.NoContent, append.StatusCode);
            await AwaitState(ci, upload, UploadStatuses.Ready);
            Assert.Equal(Digest(bytes), (await GetDraft(ci, draft.Id)).CurrentArtifact!.Sha256, ignoreCase: true);
        }
    }

    private sealed class PausedPatch : HttpContent
    {
        private readonly byte[] bytes;
        private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PausedPatch(byte[] bytes)
        {
            this.bytes = bytes;
            Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
        }

        public void Release() => resume.TrySetResult();

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.LongLength;
            return true;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            int half = bytes.Length / 2;
            await stream.WriteAsync(bytes.AsMemory(0, half));
            await stream.FlushAsync();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await stream.WriteAsync(bytes.AsMemory(half));
        }
    }
}
