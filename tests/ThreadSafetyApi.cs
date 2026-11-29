using System;
using System.Collections.Generic;
using System.Threading;

// The two tables behind wrapper lifetime are process-wide: the dynamic meta-objects a C#-declared
// signal/property/slot needs, and the destruction watches every QObject wrapper registers. They
// are written from whichever thread constructs a wrapper and from whichever thread destroys one -
// a wrapper's Dispose can run on the .NET finalizer thread, and the delete it performs runs Qt's
// destructor and the watch erase right there. An untested gap here was the tray crash: an insert
// on one thread rehashed the table another thread was traversing, and the null bucket pointer
// faulted inside QtSharp.Api.dll.
//
// This is a race harness, not a single-interleaving assertion: several threads meet at a barrier
// and first use the same C#-declared signal type at once, so the meta-object table is built and
// published concurrently; they then keep creating, emitting and destroying wrappers, so the watch
// table is inserted into and erased from concurrently. A clean run does not prove the absence of a
// race; a crash or a reported exception does prove its presence, which is what the regression is.
//
// QTSHARP_STRESS_REPEAT runs the storm more than once (default 1). The first pass is the one that
// races the one-time table build (later passes find it already published); every pass races the
// watch table and the wrapper cache. To race the first-use build again, start the process again -
// the test runner already does that once per test, and a CI loop can do it N times. See
// docs/development.md, "Race and sanitizer testing".
[Test("test-thread-safety")]
public static class ApiThreadSafetyDemo
{
    const int Threads = 8;
    const int Rounds = 500;

    public static int Run(TestContext context)
    {
        int repeat = StressRepeat();
        int baseline = ApiRuntime.WatchedObjects;
        int reported = 0;
        string lastWhat = null;
        Action<string, Exception> hook = (what, _) =>
        {
            Interlocked.Increment(ref reported);
            Volatile.Write(ref lastWhat, what);
        };
        ApiRuntime.UnhandledCallbackException += hook;

        var errors = new List<Exception>();
        bool joined = true;
        try
        {
            Console.WriteLine(
                $"[stress] {Threads} threads x {Rounds} rounds x {repeat} pass(es)");
            for (int pass = 0; pass < repeat && joined; pass++)
            {
                var start = new Barrier(Threads);
                var workers = new Thread[Threads];
                for (int i = 0; i < Threads; i++)
                {
                    workers[i] = new Thread(() =>
                    {
                        try
                        {
                            // Every worker meets here, so the first construction of the declared
                            // type - and the table build and publication it triggers - races on
                            // the first pass.
                            start.SignalAndWait();
                            for (int n = 0; n < Rounds; n++)
                            {
                                var emitter = new ApiThreadedSignal();
                                int fired = 0;
                                emitter.Tick += () => Interlocked.Increment(ref fired);
                                emitter.Fire();
                                if (Volatile.Read(ref fired) != 1)
                                    throw new InvalidOperationException(
                                        $"the signal handler ran {fired} time(s) instead of once");

                                // A plain wrapper puts the watch table under the same load without
                                // the dynamic meta-object overhead.
                                using (var plain = new QTimer())
                                {
                                }
                                emitter.Dispose();
                            }
                        }
                        catch (Exception exception)
                        {
                            lock (errors)
                                errors.Add(exception);
                        }
                    });
                    // A test that hangs must not keep the runner alive.
                    workers[i].IsBackground = true;
                    workers[i].Start();
                }

                foreach (var worker in workers)
                    joined &= worker.Join(TimeSpan.FromSeconds(60));
                if (joined)
                    start.Dispose();
                Console.WriteLine(
                    $"[stress] pass {pass + 1}/{repeat}: {(joined ? "clean" : "timed out")}"
                    + (errors.Count == 0 ? "" : $", {errors.Count} worker error(s)"));
            }
        }
        finally
        {
            ApiRuntime.UnhandledCallbackException -= hook;
        }

        context.Check(joined, "every worker finished within a minute");
        if (!joined)
            return context.ExitCode;        // the watch count below would race the stragglers

        context.Check(errors.Count == 0,
            errors.Count == 0
                ? "every worker completed without a managed exception"
                : $"a worker threw: {errors[0].GetType().Name}: {errors[0].Message}");
        context.Check(reported == 0,
            reported == 0
                ? "no callback exception crossed the native boundary"
                : $"{reported} callback exception(s) were reported ({lastWhat})");
        context.Check(ApiRuntime.WatchedObjects == baseline,
            $"every watch was erased again (got {ApiRuntime.WatchedObjects}, expected {baseline})");

        // The shared tables are still usable after the churn: a fresh instance of the raced type
        // installs the cached table and emits.
        var after = new ApiThreadedSignal();
        int afterFired = 0;
        after.Tick += () => afterFired++;
        after.Fire();
        context.Check(afterFired == 1, "the raced type still emits after the churn");
        after.Dispose();

        return context.ExitCode;
    }

    // How many times the whole storm runs. The default keeps a pull request fast; a nightly job
    // sets the variable high to buy more interleavings of the watch table and the wrapper cache
    // from the same binary.
    static int StressRepeat()
    {
        string text = Environment.GetEnvironmentVariable("QTSHARP_STRESS_REPEAT");
        if (string.IsNullOrWhiteSpace(text))
            return 1;
        if (!int.TryParse(text, out int repeat) || repeat < 1 || repeat > 100)
            throw new InvalidOperationException(
                $"QTSHARP_STRESS_REPEAT must be an integer from 1 to 100 (got '{text}')");
        return repeat;
    }
}

// The type whose dynamic meta-object every worker builds at the same time. Declared here, outside
// the test class, so nothing touches it before the threads meet at the barrier. It derives from
// QTimer rather than QObject because a wrapper can only be Dispose()d (and so destroy its native
// object) on a class the generator publishes a release path for; QTimer is the QObject with no
// GUI or event-loop needs, so it is safe to construct and destroy on a worker thread.
sealed class ApiThreadedSignal : QTimer
{
    [QtSignal] public event Action Tick;

    public void Fire() => EmitSignal(Tick);
}
