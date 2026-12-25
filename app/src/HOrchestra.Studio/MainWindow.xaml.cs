using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HOrchestra.Core;
using HOrchestra.Hods;
using Forms = System.Windows.Forms;

namespace HOrchestra.Studio
{
    public partial class MainWindow : Window
    {
        private readonly StudioHost _host;
        private Project _currentProject;
        private bool _refreshingProjects;
        private GridLength _leftColumnWidth = new GridLength(260);
        private GridLength _rightColumnWidth = new GridLength(330);
        private GridLength _bottomRowHeight = new GridLength(220);
        private bool _leftPaneCollapsed;
        private bool _rightPaneCollapsed;
        private bool _bottomPaneCollapsed;

        private static readonly string[] Screens =
        {
            "Dashboard", "Projects", "Project Map", "Tasks / Plan", "AI Council",
            "Agent Dashboard", "Workspace / Code", "Diff / Approval", "Terminal",
            "Build & Tests", "Code Review", "Skills / Hooks", "Memory / Sessions",
            "MCP / Plugins", "Logs / Audit", "Security / Settings"
        };

        private static readonly Dictionary<string, string> Descriptions = new Dictionary<string, string>
        {
            ["Dashboard"] = "Текущее состояние локальной среды, проектов, задач и запущенных агентов.",
            ["Projects"] = "Локальные проекты и их рабочие каталоги.",
            ["Project Map"] = "Файлы, символы и зависимости, полученные Project Intelligence Engine.",
            ["Tasks / Plan"] = "Создание задач, генерация и редактирование версий плана, approvals и запуск HODS DevelopmentWorkflow.",
            ["AI Council"] = "Настроенные провайдеры и их модели. Доступность API подтверждается отдельным тестом подключения.",
            ["Agent Dashboard"] = "Состояния, pause/resume/cancel и дополнительные указания для работающих HODS-агентов.",
            ["Workspace / Code"] = "Список безопасно индексированных файлов и просмотр содержимого.",
            ["Diff / Approval"] = "История patch и их статусы; построчный редактор diff будет следующим этапом.",
            ["Terminal"] = "Запуск локальных команд через HODS Tool Broker с обязательным запросом разрешения.",
            ["Build & Tests"] = "Обнаруженные профили сборки и тестирования. Каждый запуск выполняется через Tool Broker.",
            ["Code Review"] = "NOT TESTED: визуальный редактор замечаний и повторное ревью ещё не подключены.",
            ["Skills / Hooks"] = "NOT TESTED: каталог и редактор Skills/Hooks пока не подключены к UI.",
            ["Memory / Sessions"] = "NOT TESTED: управление памятью и восстановлением сессий ещё не подключено к UI.",
            ["MCP / Plugins"] = "NOT TESTED: MCP connector и Plugin System не реализованы в текущей ветке.",
            ["Logs / Audit"] = "События Core/HODS из единого журнала; секреты санитизируются до записи.",
            ["Security / Settings"] = "Сведения о локальном хранилище, провайдерах и режиме подтверждения действий."
        };

        public MainWindow(StudioHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            InitializeComponent();

            NavigationList.ItemsSource = Screens;
            _host.Agents.Changed += Agents_Changed;
            RefreshAll();
            NavigationList.SelectedIndex = 0;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshAll();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _host.Agents.Changed -= Agents_Changed;
        }

        private void Agents_Changed(AgentHandle agent)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    RefreshAgentViews();
                    RefreshLogs();
                    if (Equals(NavigationList.SelectedItem, "Agent Dashboard"))
                        RenderScreen("Agent Dashboard");
                }));
            }
            catch (InvalidOperationException) { }
        }

        private void RefreshAll()
        {
            RefreshProjects();
            RefreshProviders();
            RefreshAgentViews();
            RefreshLogs();
            StatusText.Text = _currentProject == null
                ? "Локальная среда разработки · проект не выбран"
                : "Проект: " + _currentProject.Name + " · " + _currentProject.Path;
        }

        private void RefreshProjects()
        {
            _refreshingProjects = true;
            try
            {
                var items = _host.Projects.List()
                    .Select(p => new ProjectView(p, _host.Projects.Tasks(p.Id).Count))
                    .ToList();
                ProjectsGrid.ItemsSource = items;

                var selected = items.FirstOrDefault(x => _currentProject != null && x.Id == _currentProject.Id)
                    ?? items.FirstOrDefault();
                ProjectsGrid.SelectedItem = selected;
                _currentProject = selected?.Model;
            }
            finally { _refreshingProjects = false; }

            RefreshTasks();
            if (NavigationList.SelectedItem is string screen) RenderScreen(screen);
        }

        private void RefreshTasks()
        {
            var rows = _currentProject == null
                ? new List<TaskView>()
                : _host.Projects.Tasks(_currentProject.Id).Select(t => new TaskView(t)).ToList();
            TasksGrid.ItemsSource = rows;
        }

        private void RefreshProviders()
        {
            var rows = _host.Config.Providers.Select(p =>
            {
                string roles = string.Join(", ", _host.Config.Roles
                    .Where(r => r.Value.Contains(p.Id, StringComparer.OrdinalIgnoreCase))
                    .Select(r => r.Key));
                return new ProviderView(p.Name, p.Country, p.ResolvedModel, p.Enabled ? "включён · соединение NOT TESTED" : "отключён", roles);
            }).ToList();
            ProviderGrid.ItemsSource = rows;
        }

        private List<AgentView> CurrentAgentRows()
        {
            return _host.Agents.Agents.Select(a => new AgentView(a)).ToList();
        }

        private void RefreshAgentViews()
        {
            AgentGrid.ItemsSource = CurrentAgentRows();
        }

        private List<LogView> CurrentLogRows()
        {
            return _host.Log.Search(projectId: _currentProject?.Id, limit: 150)
                .Select(e => new LogView(e)).ToList();
        }

        private void RefreshLogs()
        {
            var rows = CurrentLogRows();
            LogsGrid.ItemsSource = rows;
        }

        private void ProjectsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_refreshingProjects) return;
            var item = ProjectsGrid.SelectedItem as ProjectView;
            if (item == null) return;
            _currentProject = item.Model;
            RefreshTasks();
            StatusText.Text = "Проект: " + _currentProject.Name + " · " + _currentProject.Path;
            RefreshLogs();
            if (NavigationList.SelectedItem is string screen) RenderScreen(screen);
        }

        private void NavigationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (NavigationList.SelectedItem is string screen) RenderScreen(screen);
        }

        private void RenderScreen(string screen)
        {
            ScreenTitle.Text = screen;
            ScreenDescription.Text = Descriptions.TryGetValue(screen, out var description) ? description : "";
            switch (screen)
            {
                case "Dashboard": ScreenContent.Content = BuildDashboardPage(); break;
                case "Projects": ScreenContent.Content = BuildProjectsPage(); break;
                case "Project Map": ScreenContent.Content = BuildProjectMapPage(); break;
                case "Tasks / Plan": ScreenContent.Content = BuildTasksPage(); break;
                case "AI Council": ScreenContent.Content = BuildAiCouncilPage(); break;
                case "Agent Dashboard": ScreenContent.Content = BuildAgentPage(); break;
                case "Workspace / Code": ScreenContent.Content = BuildWorkspacePage(); break;
                case "Diff / Approval": ScreenContent.Content = BuildDiffPage(); break;
                case "Terminal": ScreenContent.Content = BuildTerminalPage(); break;
                case "Build & Tests": ScreenContent.Content = BuildAndTestPage(); break;
                case "Logs / Audit": ScreenContent.Content = BuildLogsPage(); break;
                case "Security / Settings": ScreenContent.Content = BuildSecurityPage(); break;
                default: ScreenContent.Content = BuildNotTestedPage(screen); break;
            }
        }

        private UIElement BuildDashboardPage()
        {
            var page = Page();
            int projectCount = _host.Projects.List().Count;
            int taskCount = _host.Projects.List().Sum(p => _host.Projects.Tasks(p.Id).Count);
            int agentCount = _host.Agents.Agents.Count();
            int runningCount = _host.Agents.Agents.Count(a => !a.IsFinished);

            var metrics = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
            metrics.Children.Add(Metric("Проекты", projectCount.ToString()));
            metrics.Children.Add(Metric("Задачи", taskCount.ToString()));
            metrics.Children.Add(Metric("Агенты", agentCount.ToString()));
            metrics.Children.Add(Metric("Активные агенты", runningCount.ToString()));
            page.Children.Add(metrics);
            page.Children.Add(SectionHeader("Рабочие проекты"));
            page.Children.Add(CreateGrid(_host.Projects.List().Select(p => new ProjectView(p, _host.Projects.Tasks(p.Id).Count)), 260));
            page.Children.Add(SectionHeader("Последние события"));
            page.Children.Add(CreateGrid(CurrentLogRows().Take(20), 220));
            return page;
        }

        private UIElement BuildProjectsPage()
        {
            var page = Page();
            page.Children.Add(ActionButton("Открыть каталог проекта", OpenProject_Click));
            page.Children.Add(SectionHeader("Открытые проекты"));
            page.Children.Add(CreateGrid(_host.Projects.List().Select(p => new ProjectView(p, _host.Projects.Tasks(p.Id).Count)), 360));
            page.Children.Add(InfoCard("Изоляция",
                "ProjectManager отклоняет пересекающиеся корни проектов. Исходный код остаётся в пользовательском каталоге."));
            return page;
        }

        private UIElement BuildTasksPage()
        {
            return new WorkflowWorkbench(_host, _currentProject);
        }

        internal bool WorkflowWorkbenchSelfTest()
        {
            var project = _currentProject ?? _host.Projects.List().FirstOrDefault();
            var view = new WorkflowWorkbench(_host, project);
            return view.HasExpectedControls && view.Content != null;
        }

                private UIElement BuildAiCouncilPage()
        {
            var page = Page();
            page.Children.Add(InfoCard("Provider Registry",
                "Показаны конфигурации четырёх провайдеров. Значение «включён» не означает, что API доступен: подключение не проверялось этой страницей."));
            page.Children.Add(CreateGrid(_host.Config.Providers.Select(p =>
                new ProviderView(p.Name, p.Country, p.ResolvedModel, p.Enabled ? "включён · NOT TESTED" : "отключён",
                    string.Join(", ", _host.Config.Roles.Where(r => r.Value.Contains(p.Id, StringComparer.OrdinalIgnoreCase)).Select(r => r.Key)))), 340));
            return page;
        }

        private UIElement BuildAgentPage()
        {
            var page = Page();
            page.Children.Add(InfoCard("Agent Runtime",
                "Управление выполняется через AgentRuntime. Рабочие копии агентов изолированы; изменение основного проекта возможно только после отдельного approval patch."));
            var grid = CreateGrid(CurrentAgentRows(), 300);
            page.Children.Add(grid);
            var command = new TextBox { Margin = new Thickness(3), MinWidth = 260 };
            page.Children.Add(SectionHeader("Управление выбранным агентом"));
            page.Children.Add(command);
            var actions = new WrapPanel();
            actions.Children.Add(ActionButton("Пауза", (s, e) =>
            {
                var row = grid.SelectedItem as AgentView;
                if (row != null) _host.Agents.Pause(row.AgentId);
            }));
            actions.Children.Add(ActionButton("Продолжить", (s, e) =>
            {
                var row = grid.SelectedItem as AgentView;
                if (row != null) _host.Agents.Resume(row.AgentId);
            }));
            actions.Children.Add(ActionButton("Отменить агента", (s, e) =>
            {
                var row = grid.SelectedItem as AgentView;
                if (row == null) return;
                var answer = MessageBox.Show(this, "Отменить агентскую задачу «" + row.Task + "»?",
                    "Отмена агента", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer == MessageBoxResult.Yes) _host.Agents.Cancel(row.AgentId);
            }));
            actions.Children.Add(ActionButton("Передать указание", (s, e) =>
            {
                var row = grid.SelectedItem as AgentView;
                if (row == null || string.IsNullOrWhiteSpace(command.Text)) return;
                _host.Agents.Instruct(row.AgentId, command.Text.Trim());
                command.Clear();
            }));
            page.Children.Add(actions);
            return page;
        }

                private UIElement BuildProjectMapPage()
        {
            var page = Page();
            var summary = TextBoxBlock("Индексация ещё не выполнялась.");
            page.Children.Add(summary);
            page.Children.Add(ActionButton("Построить карту проекта", async (s, e) =>
            {
                if (_currentProject == null) { summary.Text = "Сначала выберите проект."; return; }
                summary.Text = "Индексация выполняется в фоновом потоке…";
                try
                {
                    var ix = await Task.Run(() => _host.Indexer.Build(_currentProject.Path));
                    int symbols = ix.Files.Values.Sum(f => f.Symbols.Count);
                    int edges = ix.Deps.Sum(d => d.Value.Count);
                    summary.Text = "Статус: PASS (локальная индексация)\n" +
                        "Метод: " + ix.Method + "\nФайлов: " + ix.Files.Count +
                        "\nСимволов: " + symbols + "\nЗависимостей: " + edges +
                        "\nПропущено: " + ix.Skipped.Count + "\nЯзыки: " + string.Join(", ", ix.Languages);
                    ProjectMapText.Text = summary.Text;
                    OutputDock.AppendText("Project Map: " + ix.Files.Count + " файлов, " + symbols + " символов.\n");
                }
                catch (Exception ex) { summary.Text = "FAIL: " + ex.Message; }
            }));
            page.Children.Add(InfoCard("Ограничения анализа",
                "ProjectIndexer использует текстовые анализаторы. LSP/compiler semantic model в этой ветке не подключены; карта не должна трактоваться как исчерпывающий граф зависимостей."));
            return page;
        }

        private UIElement BuildWorkspacePage()
        {
            if (_currentProject == null) return BuildNotTestedPage("Workspace / Code");
            var root = _currentProject.Path;
            var page = Page();
            page.Children.Add(InfoCard("Workspace", root));
            var fileGrid = CreateGrid(new List<FileView>(), 300);
            var preview = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"), Height = 210, Margin = new Thickness(4)
            };
            fileGrid.SelectionChanged += async (s, e) =>
            {
                var file = fileGrid.SelectedItem as FileView;
                if (file == null) return;
                try
                {
                    var full = new WorkspaceGuard(root).ResolveForAgentRead(file.Path);
                    var text = await Task.Run(() =>
                    {
                        var info = new FileInfo(full);
                        if (info.Length > 1024 * 1024) return "[Preview unavailable: file exceeds 1 MiB]";
                        return File.ReadAllText(full);
                    });
                    preview.Text = text;
                }
                catch (Exception ex) { preview.Text = "Не удалось открыть файл: " + ex.Message; }
            };
            page.Children.Add(SectionHeader("Файлы проекта"));
            page.Children.Add(fileGrid);
            page.Children.Add(SectionHeader("Предпросмотр · только чтение"));
            page.Children.Add(preview);
            LoadWorkspaceFiles(root, fileGrid);
            return page;
        }

        private async void LoadWorkspaceFiles(string root, DataGrid grid)
        {
            try
            {
                var ix = await Task.Run(() => _host.Indexer.Get(root));
                grid.ItemsSource = ix.Files.Values.OrderBy(f => f.Path)
                    .Select(f => new FileView(f.Path, f.Language, f.Size, f.Symbols.Count)).ToList();
            }
            catch (Exception ex) { OutputDock.AppendText("Workspace index error: " + ex.Message + "\n"); }
        }

        private UIElement BuildDiffPage()
        {
            var page = Page();
            if (_currentProject == null)
            {
                page.Children.Add(InfoCard("Diff / Approval", "Выберите проект."));
                return page;
            }

            var rows = _host.Patches.ForProject(_currentProject.Id).Select(p => new PatchHistoryItem(p)).ToList();
            var grid = CreateGrid(rows, 230);
            var diff = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 300, Margin = new Thickness(3)
            };
            var status = TextBoxBlock("Выберите patch для просмотра.");
            grid.SelectionChanged += (s, e) =>
            {
                var row = grid.SelectedItem as PatchHistoryItem;
                var patch = row == null ? null : _host.Patches.Get(row.PatchId);
                if (patch == null) { diff.Clear(); return; }
                diff.Text = _host.Patches.UnifiedDiff(patch);
                status.Text = "Patch: " + patch.Id + "\nСтатус: " + patch.Status + "\nРиск: " + patch.Risk +
                              "\nАвтор: " + (patch.AuthorProvider ?? patch.AgentId ?? "—") +
                              "\nSHA-256: " + patch.ContentHash +
                              "\nФайлы: " + string.Join(", ", patch.Files.Select(f => f.Action + " " + f.Target));
            };

            page.Children.Add(InfoCard("Patch Review",
                "Выберите предложение и изучите полный unified diff. Для PROPOSED patch доступно модальное утверждение или отклонение; применение выполняется PatchManager с повторной проверкой хешей, workspace boundary, hooks и checkpoint."));
            page.Children.Add(grid);
            page.Children.Add(status);
            page.Children.Add(SectionHeader("Unified diff"));
            page.Children.Add(diff);
            page.Children.Add(ActionButton("Рассмотреть, утвердить и применить / отклонить", async (s, e) =>
            {
                var row = grid.SelectedItem as PatchHistoryItem;
                var patch = row == null ? null : _host.Patches.Get(row.PatchId);
                if (patch == null) { status.Text = "Сначала выберите patch."; return; }
                if (patch.Status != "PROPOSED") { status.Text = "Решение доступно только для PROPOSED. Текущий статус: " + patch.Status; return; }

                var ctx = _host.NewOperation(_currentProject, AutonomyMode.Supervised).ForTask(patch.TaskId);
                _host.Projects.StartOperation(ctx, "patch-review");
                try
                {
                    var approver = new WpfPatchApprover(_host, this);
                    bool approved = await approver.ApproveAsync(ctx, patch, "Ручная проверка из Diff / Approval", new List<ReviewPass>());
                    if (approved)
                    {
                        await _host.Patches.ApplyAsync(ctx, patch, _currentProject.Policy);
                        status.Text = "Patch применён: " + patch.Id + ". Checkpoint: " + (patch.CheckpointId ?? "—");
                    }
                    else status.Text = "Patch отклонён: " + patch.Id + ". Файлы не изменялись.";
                    _host.Projects.FinishOperation(ctx, patch.Status, status.Text);
                }
                catch (Exception ex)
                {
                    _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                    status.Text = "FAIL: " + ex.Message;
                    MessageBox.Show(this, ex.Message, "Patch не применён", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                grid.ItemsSource = _host.Patches.ForProject(_currentProject.Id).Select(p => new PatchHistoryItem(p)).ToList();
                diff.Text = _host.Patches.UnifiedDiff(_host.Patches.Get(patch.Id));
                RefreshLogs();
            }));
            return page;
        }

                private UIElement BuildTerminalPage()
        {
            var page = Page();
            if (_currentProject == null)
            {
                page.Children.Add(InfoCard("Terminal", "Сначала выберите проект."));
                return page;
            }

            var command = new TextBox { Text = "git status --short", Margin = new Thickness(3) };
            var output = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"), Height = 260, Margin = new Thickness(3)
            };
            page.Children.Add(InfoCard("Защищённый запуск",
                "Команда запускается через HODS Tool Broker в каталоге выбранного проекта. Действия, требующие разрешения, блокируются до явного подтверждения."));
            page.Children.Add(SectionHeader("Команда"));
            page.Children.Add(command);
            page.Children.Add(ActionButton("Запустить с проверкой разрешений", async (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(command.Text)) return;
                await RunTerminalCommand(command.Text, output);
            }));
            page.Children.Add(output);
            return page;
        }

        private async Task RunTerminalCommand(string command, TextBox output)
        {
            if (_currentProject == null) return;
            var ctx = _host.NewOperation(_currentProject, AutonomyMode.Supervised);
            _host.Projects.StartOperation(ctx, "terminal");
            output.Clear();
            AppendTerminal(output, "> " + command + Environment.NewLine);
            try
            {
                var cmd = ToolCommand.Parse(command);
                var result = await _host.Tools.RunAsync(ctx, cmd, _currentProject.Policy,
                    (text, isError) => Dispatcher.BeginInvoke(new Action(() =>
                        AppendTerminal(output, (isError ? "[stderr] " : "") + text))));
                AppendTerminal(output, Environment.NewLine + "State: " + result.State +
                    " · Exit: " + (result.ExitCode.HasValue ? result.ExitCode.Value.ToString() : "n/a") +
                    " · Duration: " + result.DurationMs + " ms" + Environment.NewLine);
                _host.Projects.FinishOperation(ctx, result.State, result.Output);
                OutputDock.AppendText("Terminal " + result.State + ": " + command + Environment.NewLine);
                RefreshLogs();
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                AppendTerminal(output, "FAILED: " + ex.Message + Environment.NewLine);
                RefreshLogs();
            }
        }

        private UIElement BuildAndTestPage()
        {
            var page = Page();
            if (_currentProject == null)
            {
                page.Children.Add(InfoCard("Build & Tests", "Сначала выберите проект."));
                return page;
            }

            var root = _currentProject.Path;
            var status = TextBoxBlock("Поиск профилей сборки…");
            var selector = new ComboBox { Margin = new Thickness(3), MinWidth = 300, DisplayMemberPath = "Name" };
            var actions = new WrapPanel();
            actions.Children.Add(ActionButton("Сборка", async (s, e) => await RunBuildAsync(selector, BuildKind.Build, status)));
            actions.Children.Add(ActionButton("Тесты", async (s, e) => await RunBuildAsync(selector, BuildKind.Test, status)));
            page.Children.Add(InfoCard("Build Adapter",
                "Список профилей строится ProjectIndexer/BuildService. Запуск идёт через Tool Broker и запрос разрешения; PASS ставится только по фактическому результату."));
            page.Children.Add(SectionHeader("Профиль"));
            page.Children.Add(selector);
            page.Children.Add(actions);
            page.Children.Add(status);
            LoadBuildProfiles(root, selector, status);
            return page;
        }

        private async void LoadBuildProfiles(string root, ComboBox selector, TextBox status)
        {
            try
            {
                var ix = await Task.Run(() => _host.Indexer.Get(root));
                var profiles = BuildService.Detect(ix);
                selector.ItemsSource = profiles;
                if (profiles.Count > 0) selector.SelectedIndex = 0;
                status.Text = profiles.Count == 0
                    ? "NOT TESTED: поддерживаемый профиль сборки/тестирования не обнаружен."
                    : "Обнаружено профилей: " + profiles.Count + ". Выполнение ещё не запускалось.";
            }
            catch (Exception ex) { status.Text = "FAIL при обнаружении профилей: " + ex.Message; }
        }

        private async Task RunBuildAsync(ComboBox selector, BuildKind kind, TextBox status)
        {
            if (_currentProject == null) return;
            var profile = selector.SelectedItem as BuildProfile;
            if (profile == null) { status.Text = "NOT TESTED: профиль не выбран."; return; }
            var ctx = _host.NewOperation(_currentProject, AutonomyMode.Supervised);
            _host.Projects.StartOperation(ctx, "build-" + kind.ToString().ToLowerInvariant());
            status.Text = kind + " выполняется…";
            BuildDockOutput.AppendText("Запуск " + kind + ": " + profile.Name + Environment.NewLine);
            try
            {
                var result = await _host.Build.RunAsync(ctx, profile, kind, _currentProject.Policy,
                    (text, isError) => Dispatcher.BeginInvoke(new Action(() =>
                        BuildDockOutput.AppendText((isError ? "[stderr] " : "") + text))));
                status.Text = result.Status + " · exit=" +
                    (result.ExitCode.HasValue ? result.ExitCode.Value.ToString() : "n/a") +
                    " · " + result.DurationMs + " ms\n" + result.OutputTail;
                _host.Projects.FinishOperation(ctx, result.Status, result.Reason ?? result.OutputTail);
                BuildDockOutput.AppendText("Результат: " + result.Status + Environment.NewLine);
                RefreshLogs();
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                status.Text = "FAIL: " + ex.Message;
                BuildDockOutput.AppendText("FAIL: " + ex.Message + Environment.NewLine);
                RefreshLogs();
            }
        }

        private UIElement BuildLogsPage()
        {
            var page = Page();
            page.Children.Add(InfoCard("Central Logging Manager",
                "Результаты получены через LogManager.Search. Обычные события и security audit хранятся раздельно."));
            page.Children.Add(CreateGrid(CurrentLogRows(), 420));
            return page;
        }

        private UIElement BuildSecurityPage()
        {
            var page = Page();
            page.Children.Add(InfoCard("Локальное хранилище",
                "Data root: " + _host.Paths.Root + "\n" +
                "SQLite: " + _host.Paths.Database + "\n" +
                "DPAPI CurrentUser: используется хранилищем секретов по умолчанию. Значения секретов интерфейс не читает."));
            page.Children.Add(InfoCard("Провайдеры",
                string.Join(Environment.NewLine, _host.Config.Providers.Select(p =>
                    p.Name + " · " + (p.Enabled ? "enabled" : "disabled") + " · " + p.ResolvedModel)) +
                "\n\nConnection health: NOT TESTED на этом экране."));
            page.Children.Add(InfoCard("Права действий",
                "Для режима Supervised используется WPF approval dialog с безопасным ответом по умолчанию No. " +
                "Проверки разрешений остаются на стороне HODS Tool Broker; UI не заменяет Security Manager."));
            page.Children.Add(InfoCard("Миграции и recovery",
                "Последний migration backup: " + (_host.MigrationBackup ?? "не требуется") +
                "\nConfig error: " + (_host.ConfigError ?? "нет") +
                "\nRecovery: " + Json.Write(_host.Recovery)));
            return page;
        }

        private UIElement BuildNotTestedPage(string screen)
        {
            var page = Page();
            page.Children.Add(InfoCard("NOT TESTED",
                "Экран «" + screen + "» присутствует в навигации согласно ТЗ, но production wiring и acceptance test для него ещё не реализованы. " +
                "Здесь намеренно не показываются фиктивные данные и не имитируется работоспособность."));
            page.Children.Add(SectionHeader("Остаётся подключить"));
            page.Children.Add(new TextBlock
            {
                Text = Descriptions.TryGetValue(screen, out var d) ? d : "Требуется реализация и проверка по ТЗ.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(5), Foreground = Brush("MutedBrush")
            });
            return page;
        }

        private static StackPanel Page() => new StackPanel { Margin = new Thickness(2) };

        private UIElement Metric(string title, string value)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = title, Foreground = Brush("MutedBrush"), FontSize = 11 });
            content.Children.Add(new TextBlock { Text = value, FontSize = 25, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 5, 0, 0) });
            return new Border
            {
                Background = Brush("PanelAltBrush"), BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(14), Margin = new Thickness(3),
                MinWidth = 130, Child = content
            };
        }

        private UIElement InfoCard(string title, string body)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14 });
            content.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Foreground = Brush("MutedBrush"), Margin = new Thickness(0, 5, 0, 0) });
            return new Border
            {
                Background = Brush("PanelAltBrush"), BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(12), Margin = new Thickness(3, 4, 3, 9),
                Child = content
            };
        }

        private static TextBlock SectionHeader(string text) => new TextBlock
        {
            Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14,
            Margin = new Thickness(4, 10, 4, 6)
        };

        private static TextBox TextBoxBlock(string text) => new TextBox
        {
            Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 75, Margin = new Thickness(3), VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        private Button ActionButton(string text, RoutedEventHandler action)
        {
            var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 150 };
            button.Click += action;
            return button;
        }

        private DataGrid CreateGrid<T>(IEnumerable<T> rows, double height)
        {
            return new DataGrid
            {
                ItemsSource = rows.ToList(), Height = height, Margin = new Thickness(3),
                AutoGenerateColumns = true, IsReadOnly = true, CanUserAddRows = false
            };
        }

        private Brush Brush(string key) => (Brush)FindResource(key);

        private static void AppendTerminal(TextBox output, string text)
        {
            output.AppendText(text);
            output.ScrollToEnd();
        }

        private void OpenProject_Click(object sender, RoutedEventArgs e)
        {
            using (var dialog = new Forms.FolderBrowserDialog())
            {
                dialog.Description = "Выберите корневой каталог проекта";
                dialog.ShowNewFolderButton = true;
                if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
                try
                {
                    _currentProject = _host.Projects.Open(dialog.SelectedPath);
                    RefreshAll();
                    NavigationList.SelectedItem = "Projects";
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "Не удалось открыть проект", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void NewTask_Click(object sender, RoutedEventArgs e)
        {
            if (_currentProject == null)
            {
                MessageBox.Show(this, "Сначала откройте или выберите проект.", "Новая задача",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var title = new TextBox { Margin = new Thickness(4), MinWidth = 390 };
            var body = new TextBox { Margin = new Thickness(4), Height = 110, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
            var dialog = new Window
            {
                Title = "Новая задача", Owner = this, Width = 500, Height = 300,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Brush("PanelBrush"), Foreground = Brush("TextBrush"), ResizeMode = ResizeMode.NoResize
            };
            var panel = new StackPanel { Margin = new Thickness(12) };
            panel.Children.Add(new TextBlock { Text = "Название", Margin = new Thickness(4) });
            panel.Children.Add(title);
            panel.Children.Add(new TextBlock { Text = "Описание / требования", Margin = new Thickness(4) });
            panel.Children.Add(body);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var save = new Button { Content = "Создать", MinWidth = 100 };
            var cancel = new Button { Content = "Отмена", MinWidth = 100 };
            save.Click += (s, a) =>
            {
                if (string.IsNullOrWhiteSpace(title.Text))
                {
                    MessageBox.Show(dialog, "Название задачи не может быть пустым.", "Проверка ввода",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                dialog.DialogResult = true;
            };
            cancel.Click += (s, a) => dialog.DialogResult = false;
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            dialog.Content = panel;

            if (dialog.ShowDialog() == true)
            {
                _host.Projects.CreateTask(_currentProject.Id, title.Text.Trim(), body.Text);
                RefreshAll();
                NavigationList.SelectedItem = "Tasks / Plan";
            }
        }

        private void ArchiveProject_Click(object sender, RoutedEventArgs e)
        {
            if (_currentProject == null) return;
            var result = MessageBox.Show(this,
                "Архивировать проект «" + _currentProject.Name + "»? Файлы и история останутся на диске.",
                "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (result != MessageBoxResult.Yes) return;
            _host.Projects.Archive(_currentProject.Id);
            _currentProject = null;
            RefreshAll();
        }

        private void ToggleLeftPane_Click(object sender, RoutedEventArgs e)
        {
            if (_leftPaneCollapsed)
            {
                LeftColumn.Width = _leftColumnWidth.Value > 0 ? _leftColumnWidth : new GridLength(260);
                LeftSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                _leftColumnWidth = LeftColumn.Width;
                LeftColumn.Width = new GridLength(0);
                LeftSplitter.Visibility = Visibility.Collapsed;
            }
            _leftPaneCollapsed = !_leftPaneCollapsed;
        }

        private void ToggleRightPane_Click(object sender, RoutedEventArgs e)
        {
            if (_rightPaneCollapsed)
            {
                RightColumn.Width = _rightColumnWidth.Value > 0 ? _rightColumnWidth : new GridLength(330);
                RightSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                _rightColumnWidth = RightColumn.Width;
                RightColumn.Width = new GridLength(0);
                RightSplitter.Visibility = Visibility.Collapsed;
            }
            _rightPaneCollapsed = !_rightPaneCollapsed;
        }

        private void ToggleBottomPane_Click(object sender, RoutedEventArgs e)
        {
            if (_bottomPaneCollapsed)
            {
                BottomPaneRow.Height = _bottomRowHeight.Value > 0 ? _bottomRowHeight : new GridLength(220);
                BottomSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                _bottomRowHeight = BottomPaneRow.Height;
                BottomPaneRow.Height = new GridLength(0);
                BottomSplitter.Visibility = Visibility.Collapsed;
            }
            _bottomPaneCollapsed = !_bottomPaneCollapsed;
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            _host.Log.Flush(500);
            RefreshAll();
        }
    }

    internal sealed class ProjectView
    {
        internal Project Model { get; }
        public string Name { get; }
        public string Path { get; }
        public string TaskCount { get; }
        public string GitState { get; } = "NOT TESTED";
        public string Id { get; }

        internal ProjectView(Project project, int tasks)
        {
            Model = project;
            Id = project.Id;
            Name = project.Name;
            Path = project.Path;
            TaskCount = tasks.ToString();
        }
    }

    internal sealed class TaskView
    {
        public string Title { get; }
        public string Status { get; }
        public string Updated { get; }

        internal TaskView(JObj row)
        {
            Title = row.Str("title");
            Status = row.Str("status");
            Updated = row.Str("updated_at");
        }
    }

    internal sealed class ProviderView
    {
        public string Provider { get; }
        public string Country { get; }
        public string Model { get; }
        public string State { get; }
        public string Roles { get; }

        internal ProviderView(string provider, string country, string model, string state, string roles)
        {
            Provider = provider;
            Country = country;
            Model = model;
            State = state;
            Roles = roles;
        }
    }

    internal sealed class AgentView
    {
        public string AgentId { get; }
        public string Provider { get; }
        public string Model { get; }
        public string Role { get; }
        public string Task { get; }
        public string State { get; }
        public string Activity { get; }
        public string Workspace { get; }
        public string ChangedFiles { get; }
        public string Elapsed { get; }

        internal AgentView(AgentHandle agent)
        {
            AgentId = agent.Id;
            Provider = agent.Provider;
            Model = agent.Model;
            Role = agent.Type.ToString();
            Task = agent.Title;
            State = agent.State;
            Activity = agent.Activity;
            Workspace = agent.Workspace;
            ChangedFiles = string.Join(", ", agent.ChangedFiles);
            Elapsed = agent.Elapsed.ToString(@"hh\:mm\:ss");
        }
    }

    internal sealed class LogView
    {
        public string Time { get; }
        public string Level { get; }
        public string Event { get; }
        public string Subsystem { get; }
        public string Component { get; }
        public string OperationId { get; }
        public string Details { get; }

        internal LogView(JObj row)
        {
            Time = row.Str("timestamp_utc");
            Level = row.Str("level");
            Event = row.Str("event_name");
            Subsystem = row.Str("subsystem");
            Component = row.Str("component");
            OperationId = row.Str("operation_id");
            Details = Json.Write(row);
        }
    }

    internal sealed class FileView
    {
        public string Path { get; }
        public string Language { get; }
        public long Size { get; }
        public int Symbols { get; }

        internal FileView(string path, string language, long size, int symbols)
        {
            Path = path;
            Language = language ?? "—";
            Size = size;
            Symbols = symbols;
        }
    }

    internal sealed class PatchView
    {
        public string PatchId { get; }
        public string Status { get; }
        public string Risk { get; }
        public string Author { get; }
        public int Files { get; }
        public string Paths { get; }

        internal PatchView(string id, string status, string risk, string author, int files, string paths)
        {
            PatchId = id; Status = status; Risk = risk; Author = author; Files = files; Paths = paths;
        }
    }
}