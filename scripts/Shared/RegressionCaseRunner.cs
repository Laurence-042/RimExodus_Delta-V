using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

// The worker inherits the original driver arguments, game version and working directory.
internal static class RegressionCaseRunner
{
    private const string WorkerKey = "DELTAV_CASE_WORKER";
    internal static string DirectoryForCase => Environment.GetEnvironmentVariable("DELTAV_CASE_DIRECTORY") ?? AppContext.BaseDirectory;

    internal static bool IsWorker => Environment.GetEnvironmentVariable(WorkerKey) != null;
    internal static string[] DriverArguments(string[] args) =>
        args.Where(arg => !arg.StartsWith("--case=") && !arg.StartsWith("--jobs=")).ToArray();

    internal static int Run(string suite, Dictionary<string, Action> cases, string[] requested = null,
        int jobs = 4, int timeoutSeconds = 600)
    {
        string worker = Environment.GetEnvironmentVariable(WorkerKey);
        if (worker != null)
        {
            cases[worker]();
            return 0;
        }
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        requested ??= args.Where(arg => arg.StartsWith("--case=")).Select(arg => arg.Substring(7)).ToArray();
        string jobsArg = args.SingleOrDefault(arg => arg.StartsWith("--jobs="));
        if (jobsArg != null) jobs = int.Parse(jobsArg.Substring(7));
        if (jobs < 1) throw new ArgumentOutOfRangeException(nameof(jobs));
        string[] selected = requested.Length == 0 ? cases.Keys.ToArray() : requested.Distinct(cases.Comparer).ToArray();
        foreach (string name in selected)
            if (!cases.ContainsKey(name)) throw new ArgumentException($"Unknown {suite} case '{name}'. Available: {string.Join(", ", cases.Keys)}");
        if (selected.Length == 0) throw new InvalidOperationException($"Empty {suite} suite");

        string root = Path.Combine(AppContext.BaseDirectory, suite.ToLowerInvariant() + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Console.WriteLine($"{suite} logs: {root}");
        var errors = new string[selected.Length];
        var counts = new int[selected.Length];
        Parallel.For(0, selected.Length, new ParallelOptions { MaxDegreeOfParallelism = jobs }, i =>
        {
            string name = selected[i];
            try
            {
                string directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                var start = new ProcessStartInfo(Environment.ProcessPath) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(Assembly.GetEntryAssembly().Location);
                foreach (string arg in args) start.ArgumentList.Add(arg);
                start.Environment[WorkerKey] = name;
                start.Environment["DELTAV_CASE_DIRECTORY"] = directory;
                foreach (string key in new[] { "TMP", "TEMP", "TMPDIR" }) start.Environment[key] = directory;
                using var child = Process.Start(start);
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                bool completed = child.WaitForExit(checked(timeoutSeconds * 1000));
                if (!completed)
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit();
                }
                string output = stdout.GetAwaiter().GetResult();
                File.WriteAllText(Path.Combine(root, name + ".log"), output + stderr.GetAwaiter().GetResult());
                if (!completed) errors[i] = $"timeout ({timeoutSeconds}s)";
                else if (child.ExitCode != 0) errors[i] = $"exit {child.ExitCode}";
                else counts[i] = output.Split('\n').Count(line => line.StartsWith("PASS ", StringComparison.Ordinal));
            }
            catch (Exception ex) { errors[i] = ex.ToString(); }
        });
        for (int i = 0; i < selected.Length; i++)
        {
            string id = suite.ToLowerInvariant() + " " + selected[i];
            Console.WriteLine(errors[i] == null ? $"PASS {id}" : $"FAIL {id}: {errors[i]}");
        }
        int failed = errors.Count(error => error != null);
        Console.WriteLine($"{suite}: {selected.Length - failed} passed, {failed} failed, {selected.Length} total");
        if (failed != 0) throw new Exception($"{suite} regression failed. See {root}");
        return counts.Sum();
    }
}
