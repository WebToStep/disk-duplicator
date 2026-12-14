// T-U04 probe: runs the command line of an unchanged DiskDuplicator(.test).exe without going through Program.Main.
// Under Mono, Program.Main cannot even be JIT-compiled (it references System.Windows.Application, and PresentationFramework
// does not exist there), so this launcher calls the internal DiskDuplicator.Cli.Run(string[]) by reflection instead.
//   mono CliLauncher.exe <path to DiskDuplicator.test.exe> <command> [arguments...]
// C# 5; build: csc /nologo /target:exe /out:CliLauncher.exe CliLauncher.cs
using System;
using System.Reflection;

internal static class CliLauncher
{
    static int Main(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("usage: CliLauncher <exe> <command> [args]"); return 2; }
        Assembly a = Assembly.LoadFrom(args[0]);
        Type cli = a.GetType("DiskDuplicator.Cli", true);
        MethodInfo run = cli.GetMethod("Run", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        string[] rest = new string[args.Length - 1];
        Array.Copy(args, 1, rest, 0, rest.Length);
        try
        {
            return (int)run.Invoke(null, new object[] { rest });
        }
        catch (TargetInvocationException e)
        {
            Exception x = e.InnerException ?? e;
            Console.Error.WriteLine("LAUNCHER: unhandled " + x.GetType().FullName + ": " + x.Message);
            Console.Error.WriteLine(x.StackTrace);
            return 99;
        }
    }
}
