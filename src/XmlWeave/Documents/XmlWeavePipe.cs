using System;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace XmlWeave;

internal static class XmlWeavePipe
{
    internal static async ValueTask<T> RunPipelineAsync<T>(
        Func<PipeReader, CancellationToken, ValueTask<T>> consume,
        Func<PipeWriter, CancellationToken, ValueTask> produce,
        CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var settings = new PipeOptions(pauseWriterThreshold: 65536, resumeWriterThreshold: 32768, useSynchronizationContext: false);
        var pipe = new Pipe(settings);
        Exception? failure = null;
        var result = default(T)!;
        var producing = Task.Run(ProduceAsync, CancellationToken.None);
        var consuming = Task.Run(ConsumeAsync, CancellationToken.None);
        try
        {
            await Task.WhenAll(producing, consuming).ConfigureAwait(false);
        }
        catch
        {
            if (failure is not null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
            throw;
        }
        return result;

        async Task ProduceAsync()
        {
            Exception? error = null;
            try
            {
                await produce(pipe.Writer, cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception caught)
            {
                error = caught;
                Interlocked.CompareExchange(ref failure, caught, null);
                cancellation.Cancel();
                throw;
            }
            finally
            {
                await pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
            }
        }

        async Task ConsumeAsync()
        {
            Exception? error = null;
            try
            {
                result = await consume(pipe.Reader, cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception caught)
            {
                error = caught;
                Interlocked.CompareExchange(ref failure, caught, null);
                cancellation.Cancel();
                throw;
            }
            finally
            {
                await pipe.Reader.CompleteAsync(error).ConfigureAwait(false);
            }
        }
    }
}
