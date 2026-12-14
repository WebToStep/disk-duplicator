// T-U04 probe: the smallest set of WPF and UI stand-ins that lets the non-UI sources compile without PresentationFramework.
// Each type here marks a compile-time coupling between the engine files and WPF/UI; see FINDINGS.md for where each is used.
// Not for production: these stubs do nothing.
using System;

namespace System.Windows
{
    public enum Visibility { Visible, Hidden, Collapsed }
    public enum MessageBoxButton { OK, OKCancel, YesNoCancel, YesNo }
    public enum MessageBoxImage { None, Error, Warning, Information, Question }
    public enum MessageBoxResult { None, OK, Cancel, Yes, No }
    public static class MessageBox
    {
        public static MessageBoxResult Show(string text, string caption, MessageBoxButton b, MessageBoxImage i) { Console.Error.WriteLine(caption + ": " + text); return MessageBoxResult.None; }
        public static MessageBoxResult Show(string text, string caption, MessageBoxButton b, MessageBoxImage i, MessageBoxResult d) { Console.Error.WriteLine(caption + ": " + text); return d; }
    }
    public class Application
    {
        public event Threading.DispatcherUnhandledExceptionEventHandler DispatcherUnhandledException;
        public int Run(Window w) { if (DispatcherUnhandledException != null) { } return 0; }
        public static Application Current { get { return null; } }
        public Threading.Dispatcher Dispatcher { get { return null; } }
        public ShutdownMode ShutdownMode { get; set; }
        public void Shutdown() { }
    }
    public enum ShutdownMode { OnLastWindowClose, OnMainWindowClose, OnExplicitShutdown }
    public class Window { }
}

namespace System.Windows.Threading
{
    public class DispatcherUnhandledExceptionEventArgs : EventArgs { public Exception Exception { get { return null; } } public bool Handled { get; set; } }
    public delegate void DispatcherUnhandledExceptionEventHandler(object sender, DispatcherUnhandledExceptionEventArgs e);
    public class Dispatcher
    {
        public void BeginInvoke(Action a) { a(); }
        public void Invoke(Action a) { a(); }
        public bool CheckAccess() { return true; }
    }
}

namespace System.Windows.Media
{
    public abstract class Brush { public void Freeze() { } }
    public class SolidColorBrush : Brush { public SolidColorBrush(Color c) { } }
    public struct Color { public static Color FromRgb(byte r, byte g, byte b) { return new Color(); } }
}

namespace DiskDuplicator
{
    // The WPF window class lives in Ui.cs; Program.cs keeps a reference to it for crash reports.
    internal sealed class MainUi
    {
        public System.Collections.Generic.List<DiskInfo> KnownDisks = new System.Collections.Generic.List<DiskInfo>();
        public System.Collections.Generic.List<string> KnownPaths = new System.Collections.Generic.List<string>();
        public ReportSecrets KnownSecrets { get { return null; } }
        public System.Windows.Window Window = new System.Windows.Window();
        public void StartStats() { }
        public void OpenImage(string path, bool stayInVerify) { }
        public void SelectHealth() { }
        public void SelectPartitions() { }
        public void SelectMode(JobMode m) { }
        public void ScreenshotAndExit(string path, bool demoRun) { }
    }
}
