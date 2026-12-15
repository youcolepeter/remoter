using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using RemoterClient3.Core;

namespace RemoterClient3;

public partial class App : Application
{
    private Engine? _engine;

    [DllImport("kernel32.dll")]
    private static extern bool AllocConsole();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            Util.LogError(args.Exception);
            MessageBox.Show(args.Exception.Message, "Remoter 发生错误", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error)
            {
                Util.LogError(error);
            }
        };

        var selftest = ArgumentValue(e.Args, "--selftest");
        if (selftest != null)
        {
            RunCli("selftest", () => SelfTest.Run(selftest));
            return;
        }
        var e2e = ArgumentValue(e.Args, "--e2e");
        if (e2e != null)
        {
            RunCli("e2e", () => SelfTest.RunE2E(e2e));
            return;
        }

        _engine = new Engine();
        _engine.Start();
        var window = new MainWindow(_engine);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _engine?.Shutdown();
        base.OnExit(e);
    }

    private static void RunCli(string label, Func<bool> action)
    {
        AllocConsole();
        Console.OutputEncoding = Encoding.UTF8;
        var logPath = Path.Combine(Path.GetTempPath(), $"client3-{label}.log");
        var log = new StreamWriter(logPath, false, Encoding.UTF8) { AutoFlush = true };
        Console.SetOut(new TeeWriter(Console.Out, log));
        var code = 1;
        try
        {
            code = action() ? 0 : 1;
            Console.WriteLine($"[{label}] PASS");
        }
        catch (Exception error)
        {
            Console.WriteLine($"[{label}] FAIL: {error.Message}");
            Util.LogError(error);
        }
        Console.Out.Flush();
        log.Dispose();
        Environment.Exit(code);
    }

    private sealed class TeeWriter : TextWriter
    {
        private readonly TextWriter _first;
        private readonly TextWriter _second;

        public TeeWriter(TextWriter first, TextWriter second)
        {
            _first = first;
            _second = second;
        }

        public override Encoding Encoding => _first.Encoding;

        public override void Write(char value)
        {
            _first.Write(value);
            _second.Write(value);
        }

        public override void Write(string? value)
        {
            _first.Write(value);
            _second.Write(value);
        }

        public override void WriteLine(string? value)
        {
            _first.WriteLine(value);
            _second.WriteLine(value);
        }

        public override void Flush()
        {
            _first.Flush();
            _second.Flush();
        }
    }

    private static string? ArgumentValue(string[] args, string flag)
    {
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == flag)
            {
                return index + 1 < args.Length ? args[index + 1] : "http://127.0.0.1:8787";
            }
            if (args[index].StartsWith(flag + "=", StringComparison.Ordinal))
            {
                return args[index][(flag.Length + 1)..];
            }
        }
        return null;
    }
}
