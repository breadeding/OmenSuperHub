using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OmenSuperHub.App.Lighting
{
    internal sealed class SerialLightingQueue : IDisposable
    {
        private sealed class WorkItem
        {
            public Func<CancellationToken, Task<LightingResult>> Operation;
            public CancellationTokenSource Cancellation;
            public TaskCompletionSource<LightingResult> Completion;
        }

        private readonly object syncRoot = new object();
        private readonly Queue<WorkItem> pending = new Queue<WorkItem>();
        private readonly SemaphoreSlim signal = new SemaphoreSlim(0);
        private readonly Task worker;
        private WorkItem current;
        private bool disposed;

        public SerialLightingQueue()
        {
            worker = Task.Run(RunAsync);
        }

        public Task<LightingResult> Enqueue(Func<CancellationToken, Task<LightingResult>> operation, bool replacePending = false)
        {
            if (operation == null)
                throw new ArgumentNullException("operation");

            WorkItem item = new WorkItem
            {
                Operation = operation,
                Cancellation = new CancellationTokenSource(),
                Completion = new TaskCompletionSource<LightingResult>(TaskCreationOptions.RunContinuationsAsynchronously)
            };

            lock (syncRoot)
            {
                if (disposed)
                {
                    item.Cancellation.Dispose();
                    return Task.FromResult(LightingResult.Fail("灯控队列已经释放。"));
                }

                if (replacePending)
                {
                    if (current != null)
                        current.Cancellation.Cancel();
                    while (pending.Count > 0)
                    {
                        WorkItem stale = pending.Dequeue();
                        stale.Cancellation.Cancel();
                        stale.Completion.TrySetResult(LightingResult.Cancel("已被新的灯光操作替换。"));
                        stale.Cancellation.Dispose();
                    }
                }
                else if (pending.Count >= 8)
                {
                    item.Cancellation.Dispose();
                    return Task.FromResult(LightingResult.Fail("灯控操作队列已满，请稍后重试。"));
                }

                pending.Enqueue(item);
                signal.Release();
            }
            return item.Completion.Task;
        }

        public void CancelAll()
        {
            lock (syncRoot)
            {
                if (current != null)
                    current.Cancellation.Cancel();
                while (pending.Count > 0)
                {
                    WorkItem stale = pending.Dequeue();
                    stale.Cancellation.Cancel();
                    stale.Completion.TrySetResult(LightingResult.Cancel());
                    stale.Cancellation.Dispose();
                }
            }
        }

        private async Task RunAsync()
        {
            while (true)
            {
                await signal.WaitAsync().ConfigureAwait(false);
                WorkItem item = null;
                lock (syncRoot)
                {
                    if (pending.Count > 0)
                    {
                        current = item = pending.Dequeue();
                    }
                }
                if (item == null)
                {
                    if (disposed)
                        break;
                    continue;
                }

                LightingResult result;
                try
                {
                    if (item.Cancellation.IsCancellationRequested)
                        result = LightingResult.Cancel();
                    else
                        result = await item.Operation(item.Cancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    result = LightingResult.Cancel();
                }
                catch (Exception ex)
                {
                    result = LightingResult.Fail("灯控硬件操作失败：" + ex.Message);
                }
                finally
                {
                    lock (syncRoot)
                    {
                        if (ReferenceEquals(current, item))
                            current = null;
                    }
                }

                item.Completion.TrySetResult(result);
                item.Cancellation.Dispose();
                if (disposed)
                {
                    lock (syncRoot)
                    {
                        if (pending.Count == 0)
                            break;
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (syncRoot)
            {
                if (disposed)
                    return;
                disposed = true;
            }
            CancelAll();
            signal.Release();
            try
            {
                worker.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.Info("[WARN] 灯控队列退出异常：" + ex.Message);
            }
            signal.Dispose();
        }
    }
}
