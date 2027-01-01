using System.Reflection;
using CelesteAutoRecord.Core;

internal static partial class Program
{
    private static Task DecoderThreadBudget()
    {
        var method = typeof(MediaExporter).GetMethod("VideoDecoderThreads", BindingFlags.Static | BindingFlags.NonPublic)!;
        static string Invoke(MethodInfo method, int inputs, int cores) => (string)method.Invoke(null, [inputs, cores])!;
        Check(Invoke(method, 1, 1) == "1", "Single-core decoder budget was below one.");
        Check(Invoke(method, 1, 4) == "2", "Decoder budget did not follow half the available cores.");
        Check(Invoke(method, 1, 16) == "8", "Decoder budget exceeded the cap.");
        Check(Invoke(method, 2, 16) == "4", "Decoder budget was not divided across inputs.");
        Check(Invoke(method, 16, 64) == "1", "Decoder budget did not retain one thread for each input.");
        var rejected = false;
        try { Invoke(method, 0, 8); } catch (TargetInvocationException ex) when (ex.InnerException is ArgumentOutOfRangeException) { rejected = true; }
        Check(rejected, "Invalid decoder input count was accepted.");
        return Task.CompletedTask;
    }
}
