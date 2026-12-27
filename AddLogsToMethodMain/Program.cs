using System.Diagnostics;

namespace AddLogsToMethodMain;

internal class Program
{
    private const int InstancesPerExecutable = 5;

    private static readonly string[] ExecutableNames =
    [
        "AddLogsToMethod.exe",
        "AddLogsToMethod2.exe",
        "AddLogsToMethodCpp.exe",
        "AddLogsToMethodCpp2.exe"
    ];

    static int Main(string[] args)
    {
        var outputDirectory = AppContext.BaseDirectory;
        var executablePaths = ExecutableNames
            .Select(name => (Name: name, Path: Path.Combine(outputDirectory, name)))
            .ToArray();

        foreach (var executable in executablePaths)
        {
            if (!File.Exists(executable.Path))
            {
                throw new FileNotFoundException(
                    $"Required executable '{executable.Name}' was not found in '{outputDirectory}'.",
                    executable.Path);
            }
        }

        var processes = new List<(string ExecutableName, Process Process)>();
        try
        {
            foreach (var executable in executablePaths)
            {
                for (var instance = 0; instance < InstancesPerExecutable; instance++)
                {
                    var process = Process.Start(new ProcessStartInfo
                    {
                        FileName = executable.Path,
                        WorkingDirectory = outputDirectory,
                        UseShellExecute = false
                    }) ?? throw new InvalidOperationException(
                        $"Failed to start '{executable.Name}' instance {instance + 1}.");

                    processes.Add((executable.Name, process));
                }
            }

            var failures = new List<string>();
            foreach (var entry in processes)
            {
                entry.Process.WaitForExit();
                if (entry.Process.ExitCode != 0)
                {
                    failures.Add(
                        $"{entry.ExecutableName} (PID {entry.Process.Id}) exited with code {entry.Process.ExitCode}.");
                }
            }

            if (failures.Count > 0)
            {
                throw new InvalidOperationException(
                    "One or more child processes failed:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
            }

            Console.WriteLine($"All {processes.Count} processes completed successfully.");
            return 0;
        }
        finally
        {
            foreach (var entry in processes)
            {
                if (!entry.Process.HasExited)
                {
                    entry.Process.WaitForExit();
                }

                entry.Process.Dispose();
            }
        }
    }
}
