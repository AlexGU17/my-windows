using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HOrchestra.Core;
using HOrchestra.Hods;

namespace HOrchestra.Studio
{
    public partial class App : Application
    {
        private StudioHost _host;
        private string _selfTestRoot;
        private bool _selfTest;

        internal StudioHost Host => _host;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            _selfTest = e.Args != null && e.Args.Length > 0 &&
                string.Equals(e.Args[0], "--selftest", StringComparison.OrdinalIgnoreCase);

            try
            {
                if (_selfTest) StartSelfTest(e.Args);
                else
                {
                    _host = new StudioHost(new AppPaths(), gate: new WpfApprovalGate());
                    var window = new MainWindow(_host);
                    MainWindow = window;
                    window.Show();
                }
            }
            catch (Exception ex)
            {
                if (_selfTest)
                {
                    string report = e.Args.Length > 1 ? e.Args[1] : Path.Combine(Path.GetTempPath(), "hcs-studio-selftest");
                    WriteSelfTestFailure(report, ex);
                    Shutdown(1);
                }
                else
                {
                    MessageBox.Show("Не удалось запустить H-Orchestra Code Studio.\n\n" + ex,
                        "H-Orchestra Code Studio", MessageBoxButton.OK, MessageBoxImage.Error);
                    Shutdown(1);
                }
            }
        }

        private void StartSelfTest(string[] args)
        {
            string reportDir = args.Length > 1 ? Path.GetFullPath(args[1]) :
                Path.Combine(Path.GetTempPath(), "hcs-studio-selftest");
            Directory.CreateDirectory(reportDir);

            _selfTestRoot = Path.Combine(Path.GetTempPath(), "hcs-studio-" + Guid.NewGuid().ToString("N"));
            string dataRoot = Path.Combine(_selfTestRoot, "data");
            string projectRoot = Path.Combine(_selfTestRoot, "sample-project");
            Directory.CreateDirectory(projectRoot);
            File.WriteAllText(Path.Combine(projectRoot, "README.md"),
                "# Code Studio UI self-test\n\nSample project used only by CI.\n");

            _host = new StudioHost(new AppPaths(dataRoot), gate: new DenyAllGate());
            var project = _host.Projects.Open(projectRoot, "UI self-test project");
            string taskId = _host.Projects.CreateTask(project.Id, "UI smoke test", "Verify the desktop shell and local project services.");
            _host.Log.Flush();

            if (_host.Projects.List().Count != 1)
                throw new InvalidOperationException("Project service did not return the self-test project.");
            if (_host.Projects.Tasks(project.Id).Count != 1 || string.IsNullOrEmpty(taskId))
                throw new InvalidOperationException("Task service did not persist the self-test task.");
            if (_host.Log.Search(text: "project.opened", limit: 20).Count == 0)
                throw new InvalidOperationException("Project activity was not written to the central log.");

            var window = new MainWindow(_host);
            MainWindow = window;
            window.Show();
            if (!window.WorkflowWorkbenchSelfTest())
                throw new InvalidOperationException("One or more development workbenches (Tasks/Plan, Diff/Approval, Code Review, Conflict) were not initialized.");

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    window.UpdateLayout();
                    int width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
                    int height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
                    if (width < 800 || height < 500)
                        throw new InvalidOperationException("Main window was not laid out: " + width + "x" + height);

                    var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    using (var stream = File.Create(Path.Combine(reportDir, "main-window.png")))
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        encoder.Save(stream);
                    }

                    File.WriteAllText(Path.Combine(reportDir, "selftest.txt"),
                        "PASS WPF application startup\n" +
                        "PASS StudioHost initialization and SQLite migrations\n" +
                        "PASS project open/list service\n" +
                        "PASS task create/list service\n" +
                        "PASS central project logging\n" +
                        "PASS Tasks/Plan workflow workbench controls\n" +
                        "PASS Diff/Approval, Code Review and Conflict workbench controls\n" +
                        "PASS main window layout and screenshot\n" +
                        "UI self-test completed.\n");
                    Shutdown(0);
                }
                catch (Exception ex)
                {
                    WriteSelfTestFailure(reportDir, ex);
                    Shutdown(1);
                }
            }));
        }

        private static void WriteSelfTestFailure(string reportDir, Exception error)
        {
            try
            {
                Directory.CreateDirectory(reportDir);
                File.WriteAllText(Path.Combine(reportDir, "selftest.txt"),
                    "FAIL UI self-test\n" + error);
            }
            catch (Exception) { }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _host?.Dispose(); }
            finally
            {
                if (_selfTest && !string.IsNullOrEmpty(_selfTestRoot))
                {
                    try { if (Directory.Exists(_selfTestRoot)) Directory.Delete(_selfTestRoot, true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                base.OnExit(e);
            }
        }
    }

    internal sealed class WpfApprovalGate : IApprovalGate
    {
        public System.Threading.Tasks.Task<bool> AskAsync(ApprovalRequest request)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return System.Threading.Tasks.Task.FromResult(false);

            return dispatcher.InvokeAsync(() =>
            {
                string message =
                    "Действие: " + request.Action + "\n" +
                    "Объект: " + (request.Resource ?? "не указан") + "\n" +
                    "Риск: " + (request.Risk ?? "не указан") + "\n" +
                    "Проект: " + (request.Context?.ProjectId ?? "нет") + "\n" +
                    "Операция: " + (request.Context?.OperationId ?? "нет") + "\n\n" +
                    (request.Details ?? request.Title ?? "Подтвердить выполнение действия?");
                var owner = Application.Current.MainWindow;
                var result = owner == null
                    ? MessageBox.Show(message, "Требуется подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                    : MessageBox.Show(owner, message, "Требуется подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                return result == MessageBoxResult.Yes;
            }, DispatcherPriority.Normal).Task;
        }
    }
}