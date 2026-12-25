using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Octri.Internal;

/// <summary>
/// The bounded queue in front of the network. Adding never waits. One task
/// drains it, and only exists while there is something to send, so an idle
/// application carries no extra thread.
/// </summary>
/// <remarks>
/// A payload that is alone in the queue is sent as one JSON object. Payloads
/// that pile up behind a request are sent together as an array, which the
/// ingest endpoints accept the same way. Events and spans go to different
/// endpoints and arrive interleaved, so a batch is picked from the whole queue
/// and not only from its front.
/// </remarks>
internal sealed class Outbox
{
    private const int MaxBatchItems = 50;
    private const int MaxBatchBytes = 512 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    private readonly object _gate = new object();
    private readonly LinkedList<Delivery> _queue = new LinkedList<Delivery>();
    private readonly List<Waiter> _waiters = new List<Waiter>();
    private bool _draining;
    private long _accepted;
    private long _settled;

    public bool IsIdle
    {
        get
        {
            lock (_gate) return _accepted == _settled;
        }
    }

    /// <summary>Whether a payload would be dropped. Asked before the work of building one.</summary>
    public bool IsFull(Settings settings)
    {
        lock (_gate) return _accepted - _settled >= settings.MaxQueueSize;
    }

    /// <summary>Queues a payload, or drops it when the queue is full.</summary>
    public bool Add(Delivery delivery)
    {
        lock (_gate)
        {
            // Counts what is being sent as well: that is memory held too.
            if (_accepted - _settled >= delivery.Settings.MaxQueueSize) return false;
            delivery.Number = ++_accepted;
            _queue.AddLast(delivery);
            if (_draining) return true;
            _draining = true;
        }

        // The drain must not inherit the caller's request: its span would be
        // the parent of the delivery itself.
        if (ExecutionContext.IsFlowSuppressed())
        {
            _ = Task.Run(DrainAsync);
        }
        else
        {
            using (ExecutionContext.SuppressFlow()) _ = Task.Run(DrainAsync);
        }

        return true;
    }

    /// <summary>Waits until everything queued before the call was sent or given up on.</summary>
    public async Task<bool> FlushAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Waiter waiter;
        lock (_gate)
        {
            if (_accepted == _settled) return true;
            waiter = new Waiter(_accepted);
            _waiters.Add(waiter);
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(timeout < TimeSpan.Zero ? Timeout.InfiniteTimeSpan : timeout, cancellation.Token);
        var finished = await Task.WhenAny(waiter.Task, delay).ConfigureAwait(false) == waiter.Task;
#if NET
        await cancellation.CancelAsync().ConfigureAwait(false);
#else
        cancellation.Cancel();
#endif
        if (!finished)
        {
            lock (_gate) _waiters.Remove(waiter);
        }

        return finished;
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            var batch = Take();
            if (batch.Count == 0) return;
            try
            {
                await SendAsync(batch).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Monitoring must never affect the application.
            }

            Settle(batch.Count);
        }
    }

    private List<Delivery> Take()
    {
        var batch = new List<Delivery>();
        lock (_gate)
        {
            var bytes = 0;
            for (var node = _queue.First; node is not null && batch.Count < MaxBatchItems;)
            {
                var next = node;
                node = node.Next;
                if (batch.Count > 0)
                {
                    if (!batch[0].Accepts(next.Value)) continue;
                    if (bytes + next.Value.Size > MaxBatchBytes) break;
                }

                bytes += next.Value.Size;
                batch.Add(next.Value);
                _queue.Remove(next);
            }

            if (batch.Count == 0) _draining = false;
        }

        return batch;
    }

    private void Settle(int count)
    {
        List<Waiter>? ready = null;
        lock (_gate)
        {
            _settled += count;

            // What is left keeps its order, so its front is the oldest.
            var oldest = _queue.First?.Value.Number ?? long.MaxValue;
            for (var index = _waiters.Count - 1; index >= 0; index--)
            {
                if (_waiters[index].Target >= oldest) continue;
                (ready ??= new List<Waiter>()).Add(_waiters[index]);
                _waiters.RemoveAt(index);
            }
        }

        if (ready is null) return;
        foreach (var waiter in ready) waiter.Complete();
    }

    private static async Task SendAsync(List<Delivery> batch)
    {
        var first = batch[0];
        if (batch.Count == 1)
        {
            await PostAsync(first.Settings, first.Path, first.Body, first.IdempotencyKey).ConfigureAwait(false);
            return;
        }

        var body = new StringBuilder("[");
        var keys = new StringBuilder();
        foreach (var delivery in batch)
        {
            if (body.Length > 1) body.Append(',');
            body.Append(delivery.Body);
            keys.Append(delivery.IdempotencyKey).Append('\n');
        }

        var status = await PostAsync(first.Settings, first.Path, body.Append(']').ToString(), Digest(keys.ToString())).ConfigureAwait(false);

        // One payload the service will not take must not cost the others.
        if (status is not (400 or 413 or 422)) return;
        foreach (var delivery in batch)
        {
            try
            {
                await PostAsync(delivery.Settings, delivery.Path, delivery.Body, delivery.IdempotencyKey).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The next one still deserves its attempt.
            }
        }
    }

    private static async Task<int> PostAsync(Settings settings, string path, string body, string idempotencyKey)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout);
        using var content = new ByteArrayContent(Utf8.GetBytes(body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Url + path) { Content = content };
        request.Headers.TryAddWithoutValidation("idempotency-key", idempotencyKey);
        request.Headers.TryAddWithoutValidation("user-agent", UserAgent.Value);
        if (!string.IsNullOrEmpty(settings.Token))
        {
            request.Headers.TryAddWithoutValidation("authorization", "Bearer " + settings.Token);
        }

        using var response = await settings.Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
        return (int)response.StatusCode;
    }

    private static string Digest(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
#if NET
        return Ids.Hex(SHA256.HashData(bytes));
#else
        using var sha = SHA256.Create();
        return Ids.Hex(sha.ComputeHash(bytes));
#endif
    }

    private sealed class Waiter
    {
        private readonly TaskCompletionSource<bool> _source =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public Waiter(long target) => Target = target;

        public long Target { get; }

        public Task Task => _source.Task;

        public void Complete() => _source.TrySetResult(true);
    }
}
