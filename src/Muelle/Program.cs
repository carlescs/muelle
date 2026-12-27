using System.Runtime.InteropServices;
using Muelle;
using Muelle.Common;

using var stop = new CancellationTokenSource();
void Stop(PosixSignalContext signal)
{
    signal.Cancel = true; // se termina con orden, no de golpe
    stop.Cancel();
}
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
try
{
    await new App(Environment.GetEnvironmentVariable, Console.Out).RunAsync(args, stop.Token);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 0;
}
catch (Exception e)
{
    Log.Print(e.Message);
    return 1;
}
