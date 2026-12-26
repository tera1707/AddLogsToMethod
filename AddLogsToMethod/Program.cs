// 親プロセスは自分自身と同じ実行ファイルを --worker 引数付きで7つ起動し、
// 自身を含む合計8プロセスでLogMethodを並行実行してログ書き込みの排他制御を確認します。
// ワーカーは --worker 引数で起動し、再帰的なプロセス起動をせずにLogMethodを実行します。
using System.Diagnostics;

namespace AddLogsToMethod;

internal class Program
{
    private const int ProcessCount = 8;
    private const string WorkerArgument = "--worker";

    static AnotherClass ac = new();
    static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == WorkerArgument)
        {
            LogMethod();
            return;
        }

        var processPath = Environment.ProcessPath
                          ?? throw new InvalidOperationException("Could not determine the current process path.");
        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false
        };

        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
        }

        startInfo.ArgumentList.Add(WorkerArgument);

        var processes = new List<Process>();
        try
        {
            for (var i = 1; i < ProcessCount; i++)
            {
                var process = Process.Start(startInfo)
                              ?? throw new InvalidOperationException("Failed to start a worker process.");
                processes.Add(process);
            }

            LogMethod();

            foreach (var process in processes)
            {
                process.WaitForExit();
            }

            foreach (var process in processes)
            {
                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"Worker process {process.Id} exited with code {process.ExitCode}.");
                }
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    static void LogMethod()
    {
        Console.WriteLine($"Main LogMethod()");

        ac.LogMethod();
    }
}

internal class AnotherClass
{
    public void LogMethod()
    {
        Console.WriteLine("AnotherClass LogMethod()");
    }
}