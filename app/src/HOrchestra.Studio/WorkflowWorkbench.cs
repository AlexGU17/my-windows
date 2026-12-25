using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HOrchestra.Core;
using HOrchestra.Hods;

namespace HOrchestra.Studio
{
    /// <summary>
    /// Рабочее место сквозного цикла: задача → план → утверждение → HODS workflow → diff/approval → результат.
    /// UI не исполняет изменения самостоятельно: запись выполняется только DevelopmentWorkflow/PatchManager.
    /// </summary>
    public sealed class WorkflowWorkbench : UserControl
    {
        private readonly StudioHost _host;
        private readonly Project _project;
        private readonly ComboBox _tasks = new ComboBox();
        private readonly TextBox _taskTitle = new TextBox();
        private readonly TextBox _taskBody = new TextBox();
        private readonly TextBox _planJson = new TextBox();
        private readonly TextBox _planText = new TextBox();
        private readonly TextBox _reportText = new TextBox();
        private readonly TextBox _status = new TextBox();
        private readonly DataGrid _steps = new DataGrid();
        private readonly WorkflowConflictPanel _conflictPanel;
        private readonly Button _generateButton;
        private readonly Button _saveVersionButton;
        private readonly Button _approvePlanButton;
        private readonly Button _rejectPlanButton;
        private readonly Button _executeButton;
        private readonly Button _cancelButton;
        private readonly Button _acceptResultButton;
        private readonly Button _rejectResultButton;
        private Plan _plan;
        private WorkflowReport _report;
        private OperationContext _workflowContext;
        private CancellationTokenSource _workflowCancellation;
        private bool _loadingTasks;
        private bool _running;

        internal bool HasExpectedControls { get; private set; }

        public WorkflowWorkbench(StudioHost host, Project project)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _project = project;
            _generateButton = Button("Сгенерировать план", GeneratePlan_Click);
            _saveVersionButton = Button("Сохранить новую редакцию", SavePlanVersion_Click);
            _approvePlanButton = Button("Утвердить план", ApprovePlan_Click);
            _rejectPlanButton = Button("Отклонить план", RejectPlan_Click);
            _executeButton = Button("Запустить утверждённый план", ExecutePlan_Click);
            _cancelButton = Button("Отменить workflow", CancelWorkflow_Click);
            _acceptResultButton = Button("Подтвердить итог", (s, e) => DecideResult(true));
            _rejectResultButton = Button("Отклонить итоговый отчёт", (s, e) => DecideResult(false));
            _conflictPanel = new WorkflowConflictPanel(_host, _project);

            Content = BuildContent();
            HasExpectedControls = _tasks != null && _planJson != null && _steps != null &&
                                  _generateButton != null && _approvePlanButton != null && _executeButton != null;
            if (_project == null)
            {
                _status.Text = "Сначала откройте или выберите проект.";
                SetPlanActions(false);
                _generateButton.IsEnabled = false;
            }
            else LoadTasks(null);
        }

        private UIElement BuildContent()
        {
            var root = new StackPanel { Margin = new Thickness(2) };
            if (_project == null)
            {
                root.Children.Add(Card("Рабочий процесс", "Выберите проект, чтобы создавать задачи и запускать HODS."));
                root.Children.Add(_status);
                return root;
            }

            root.Children.Add(Card("Проект", _project.Name + Environment.NewLine + _project.Path));
            root.Children.Add(Section("1. Задача"));
            _tasks.MinWidth = 420;
            _tasks.Margin = new Thickness(3);
            _tasks.DisplayMemberPath = "Display";
            _tasks.SelectionChanged += Tasks_SelectionChanged;
            root.Children.Add(_tasks);

            _taskTitle.Margin = new Thickness(3);
            _taskTitle.MinWidth = 360;
            _taskTitle.Height = 30;
            _taskTitle.Text = "";
            root.Children.Add(new TextBlock { Text = "Название новой задачи", Margin = new Thickness(4, 7, 4, 1) });
            root.Children.Add(_taskTitle);
            _taskBody.Margin = new Thickness(3);
            _taskBody.Height = 82;
            _taskBody.AcceptsReturn = true;
            _taskBody.TextWrapping = TextWrapping.Wrap;
            root.Children.Add(new TextBlock { Text = "Описание и дополнительные требования", Margin = new Thickness(4, 5, 4, 1) });
            root.Children.Add(_taskBody);

            var taskButtons = new WrapPanel();
            taskButtons.Children.Add(Button("Создать задачу", CreateTask_Click));
            taskButtons.Children.Add(Button("Обновить список", (s, e) => LoadTasks(SelectedTask?.Id)));
            taskButtons.Children.Add(_generateButton);
            root.Children.Add(taskButtons);

            root.Children.Add(Section("2. План разработки"));
            root.Children.Add(Card("Безопасность Plan Mode",
                "Генерация плана не изменяет файлы проекта. Контекст передаётся провайдерам только после проверки разрешений и согласия проекта. " +
                "План сохраняется как DRAFT; выполнение недоступно до отдельного утверждения пользователем."));

            _steps.AutoGenerateColumns = true;
            _steps.IsReadOnly = true;
            _steps.CanUserAddRows = false;
            _steps.Height = 150;
            _steps.Margin = new Thickness(3);
            root.Children.Add(new TextBlock { Text = "Шаги, роли, зависимости и изменяемые файлы", Margin = new Thickness(4, 5, 4, 1) });
            root.Children.Add(_steps);

            root.Children.Add(new TextBlock { Text = "Редактируемое тело плана (JSON). Сохранение создаёт новую версию и сбрасывает утверждение.", Margin = new Thickness(4, 7, 4, 1), TextWrapping = TextWrapping.Wrap });
            _planJson.AcceptsReturn = true;
            _planJson.TextWrapping = TextWrapping.NoWrap;
            _planJson.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _planJson.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            _planJson.FontFamily = new FontFamily("Consolas");
            _planJson.Height = 220;
            _planJson.Margin = new Thickness(3);
            root.Children.Add(_planJson);

            var planButtons = new WrapPanel();
            planButtons.Children.Add(_saveVersionButton);
            planButtons.Children.Add(_approvePlanButton);
            planButtons.Children.Add(_rejectPlanButton);
            planButtons.Children.Add(_executeButton);
            root.Children.Add(planButtons);

            _planText.IsReadOnly = true;
            _planText.AcceptsReturn = true;
            _planText.TextWrapping = TextWrapping.Wrap;
            _planText.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _planText.Height = 170;
            _planText.Margin = new Thickness(3);
            root.Children.Add(new TextBlock { Text = "План для чтения", Margin = new Thickness(4, 7, 4, 1) });
            root.Children.Add(_planText);

            root.Children.Add(Section("3. Выполнение и контроль"));
            _status.IsReadOnly = true;
            _status.AcceptsReturn = true;
            _status.TextWrapping = TextWrapping.Wrap;
            _status.MinHeight = 42;
            _status.Margin = new Thickness(3);
            root.Children.Add(_status);
            var executionButtons = new WrapPanel();
            executionButtons.Children.Add(_cancelButton);
            executionButtons.Children.Add(_acceptResultButton);
            executionButtons.Children.Add(_rejectResultButton);
            root.Children.Add(executionButtons);

            _reportText.IsReadOnly = true;
            _reportText.AcceptsReturn = true;
            _reportText.TextWrapping = TextWrapping.NoWrap;
            _reportText.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _reportText.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            _reportText.FontFamily = new FontFamily("Consolas");
            _reportText.Height = 260;
            _reportText.Margin = new Thickness(3);
            root.Children.Add(new TextBlock { Text = "Отчёт workflow / Quality Gates / операция", Margin = new Thickness(4, 7, 4, 1) });
            root.Children.Add(_reportText);
            root.Children.Add(_conflictPanel);

            SetPlanActions(false);
            SetResultActions(false);
            _cancelButton.IsEnabled = false;
            return root;
        }

        private static TextBlock Section(string text) => new TextBlock
        {
            Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(4, 14, 4, 5)
        };

        private static Border Card(string title, string body)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2) });
            panel.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2) });
            return new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(65, 78, 98)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8), Margin = new Thickness(3, 5, 3, 8),
                Child = panel
            };
        }

        private static Button Button(string text, RoutedEventHandler click)
        {
            var b = new Button { Content = text, Margin = new Thickness(3), Padding = new Thickness(10, 5, 10, 5), MinHeight = 30 };
            b.Click += click;
            return b;
        }

        private WorkflowTaskChoice SelectedTask => _tasks.SelectedItem as WorkflowTaskChoice;

        private void LoadTasks(string selectedId)
        {
            if (_project == null) return;
            _loadingTasks = true;
            try
            {
                var list = _host.Projects.Tasks(_project.Id).Select(r => new WorkflowTaskChoice(r)).ToList();
                _tasks.ItemsSource = list;
                _tasks.SelectedItem = list.FirstOrDefault(x => x.Id == selectedId) ?? list.FirstOrDefault();
            }
            finally { _loadingTasks = false; }
            LoadSelectedTask();
        }

        private void Tasks_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loadingTasks) LoadSelectedTask();
        }

        private void LoadSelectedTask()
        {
            var task = SelectedTask;
            if (task == null)
            {
                _plan = null;
                _planJson.Clear();
                _planText.Clear();
                _steps.ItemsSource = null;
                SetPlanActions(false);
                _status.Text = "Создайте или выберите задачу.";
                return;
            }

            _taskTitle.Text = task.Title;
            _taskBody.Text = task.Body;
            _plan = _host.Plans.ForTask(task.Id);
            _report = null;
            _workflowContext = null;
            _reportText.Clear();
            _conflictPanel.SetReport(null);
            RenderPlan();
            SetResultActions(false);
            _status.Text = "Задача: " + task.Title + " · статус: " + task.Status;
        }

        private async void CreateTask_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_taskTitle.Text))
                    throw new ArgumentException("Введите название задачи.");
                var id = _host.Projects.CreateTask(_project.Id, _taskTitle.Text, _taskBody.Text);
                LoadTasks(id);
                _status.Text = "Задача создана: " + id;
            }
            catch (Exception ex) { ShowError("Создание задачи", ex); }
        }

        private async void GeneratePlan_Click(object sender, RoutedEventArgs e)
        {
            var task = SelectedTask;
            if (task == null) { _status.Text = "Сначала создайте или выберите задачу."; return; }
            if (_running) return;

            var request = (task.Title + Environment.NewLine + (_taskBody.Text ?? "")).Trim();
            if (request.Length < 4) { _status.Text = "Описание задачи слишком короткое."; return; }
            var ctx = _host.NewOperation(_project, AutonomyMode.Plan).ForTask(task.Id);
            _host.Projects.StartOperation(ctx, "plan-generate");
            SetBusy(true, "Plan Mode: анализирую проект и формирую план. Файлы проекта не изменяются.");
            try
            {
                var plan = await _host.Plans.GenerateAsync(ctx, _project, task.Id, request,
                    message => Dispatcher.BeginInvoke(new Action(() => _status.Text = message)));
                _plan = plan;
                RenderPlan();
                _host.Projects.FinishOperation(ctx, "COMPLETED", "План " + plan.Id + " версия " + plan.Version + " создан в статусе " + plan.Status);
                _status.Text = "План создан: " + plan.Id + " · версия " + plan.Version + " · DRAFT. Требуется утверждение.";
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                ShowError("Генерация плана", ex);
            }
            finally { SetBusy(false, _status.Text); }
        }

        private void SavePlanVersion_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var task = SelectedTask ?? throw new InvalidOperationException("Выберите задачу.");
                if (_plan == null) throw new InvalidOperationException("Сначала сформируйте план.");
                var body = Json.ParseObj(_planJson.Text);
                var edited = Plan.FromBody(body);
                edited.Id = _plan.Id;
                edited.TaskId = task.Id;
                edited.Author = "user:" + Environment.UserName;
                var saved = _host.Plans.Save(edited, _project.Path);
                _plan = saved;
                RenderPlan();
                SetResultActions(false);
                _report = null;
                _status.Text = "Сохранена новая редакция плана: версия " + saved.Version + " · статус DRAFT. Прежние approvals отозваны.";
            }
            catch (Exception ex) { ShowError("Сохранение новой редакции", ex); }
        }

        private void ApprovePlan_Click(object sender, RoutedEventArgs e)
        {
            var task = SelectedTask;
            if (task == null || _plan == null || _plan.Status != "DRAFT") return;
            var answer = MessageBox.Show(Window.GetWindow(this),
                "Утвердить план " + _plan.Id + " версии " + _plan.Version + "?\n\n" +
                _plan.ToText() + "\n\nПосле утверждения его можно будет запустить. Изменение плана создаст новую версию.",
                "Утверждение плана", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            var ctx = _host.NewOperation(_project, AutonomyMode.Supervised).ForTask(task.Id);
            _host.Projects.StartOperation(ctx, "plan-approve");
            try
            {
                _host.Plans.Approve(ctx, _plan, Environment.UserName);
                _host.Projects.FinishOperation(ctx, "APPROVED", "План " + _plan.Id + " версия " + _plan.Version);
                RenderPlan();
                _status.Text = "План утверждён пользователем. Следующий шаг — отдельный запуск workflow.";
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                ShowError("Утверждение плана", ex);
            }
        }

        private void RejectPlan_Click(object sender, RoutedEventArgs e)
        {
            var task = SelectedTask;
            if (task == null || _plan == null || _plan.Status != "DRAFT") return;
            var answer = MessageBox.Show(Window.GetWindow(this),
                "Отклонить план " + _plan.Id + " версии " + _plan.Version + "?",
                "Отклонение плана", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            var ctx = _host.NewOperation(_project, AutonomyMode.Supervised).ForTask(task.Id);
            _host.Projects.StartOperation(ctx, "plan-reject");
            try
            {
                _host.Plans.Reject(ctx, _plan, Environment.UserName);
                _host.Projects.FinishOperation(ctx, "REJECTED", "План " + _plan.Id + " версия " + _plan.Version);
                RenderPlan();
                _status.Text = "План отклонён. Исходные файлы проекта не изменялись.";
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                ShowError("Отклонение плана", ex);
            }
        }

        private async void ExecutePlan_Click(object sender, RoutedEventArgs e)
        {
            var task = SelectedTask;
            if (task == null || _plan == null || _plan.Status != "APPROVED")
            {
                _status.Text = "Для запуска требуется последняя утверждённая версия плана.";
                return;
            }
            if (_running) return;
            var answer = MessageBox.Show(Window.GetWindow(this),
                "Запустить HODS workflow по утверждённому плану?\n\nАгенты будут работать в отдельных workspace. " +
                "Изменения попадут в проект только после просмотра diff и отдельного подтверждения каждого patch.",
                "Запуск разработки", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;

            _workflowCancellation = new CancellationTokenSource();
            var ctx = _host.NewOperation(_project, AutonomyMode.Supervised, _workflowCancellation.Token).ForTask(task.Id);
            _workflowContext = ctx;
            _report = null;
            _reportText.Clear();
            SetResultActions(false);
            SetBusy(true, "Запускаю DevelopmentWorkflow…");
            try
            {
                _report = await _host.Workflow.ExecuteAsync(ctx, _project, _plan,
                    new WpfPatchApprover(_host, Window.GetWindow(this)),
                    message => Dispatcher.BeginInvoke(new Action(() => _status.Text = message)));
                _reportText.Text = _report.ToText();
                _conflictPanel.SetReport(_report);
                SetResultActions(true);
                _status.Text = "Workflow завершён: " + _report.Status + ". Итоговое решение пользователя ещё не принято.";
            }
            catch (Exception ex)
            {
                ShowError("DevelopmentWorkflow", ex);
                _status.Text = "Workflow завершился с ошибкой: " + ex.Message;
            }
            finally
            {
                SetBusy(false, _status.Text);
                _workflowCancellation?.Dispose();
                _workflowCancellation = null;
            }
        }

        private void CancelWorkflow_Click(object sender, RoutedEventArgs e)
        {
            if (_workflowCancellation == null) return;
            var answer = MessageBox.Show(Window.GetWindow(this),
                "Отменить выполнение? Уже применённые и подтверждённые patch останутся в проекте.",
                "Отмена workflow", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes)
            {
                _workflowCancellation.Cancel();
                _status.Text = "Запрошена отмена workflow. Текущий процесс завершает отмену.";
            }
        }

        private void DecideResult(bool approve)
        {
            if (_report == null || _workflowContext == null) return;
            var answer = MessageBox.Show(Window.GetWindow(this),
                (approve ? "Принять" : "Отклонить") + " итог операции " + _report.OperationId + "?\n\n" +
                "Статус: " + _report.Status + "\nГотовность по Quality Gates: " + (_report.Ready ? "PASS" : "NOT READY") + "\n\nВажно: это решение фиксирует итоговый статус и не откатывает patch, уже применённые после отдельных подтверждений. Откат файлов — отдельная операция.",
                "Итоговое решение", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            try
            {
                _host.Workflow.Decide(_workflowContext, _report, approve, Environment.UserName);
                _reportText.Text = _report.ToText() + Environment.NewLine + "Решение пользователя: " + (approve ? "APPROVED" : "REJECTED") +
                                   Environment.NewLine + "ReleaseReady: " + (_report.Ready ? "PASS" : "NOT READY");
                _status.Text = "Итоговое решение записано. ReleaseReady=" + (_report.Ready ? "true" : "false") +
                               " (все обязательные Quality Gates должны быть PASS).";
                SetResultActions(false);
            }
            catch (Exception ex) { ShowError("Итоговое решение", ex); }
        }

        private void RenderPlan()
        {
            if (_plan == null)
            {
                _planJson.Clear();
                _planText.Clear();
                _steps.ItemsSource = null;
                SetPlanActions(false);
                return;
            }
            _planJson.Text = Json.Write(_plan.Body(), true);
            _planText.Text = _plan.ToText() + Environment.NewLine +
                             "План: " + _plan.Id + " · версия " + _plan.Version + " · статус " + _plan.Status +
                             " · автор " + (_plan.Author ?? "—") + " · утверждён " + (_plan.ApprovedBy ?? "—");
            _steps.ItemsSource = _plan.Steps.Select(s => new PlanStepView(s)).ToList();
            bool draft = _plan.Status == "DRAFT";
            bool approved = _plan.Status == "APPROVED";
            _saveVersionButton.IsEnabled = true;
            _approvePlanButton.IsEnabled = draft;
            _rejectPlanButton.IsEnabled = draft;
            _executeButton.IsEnabled = approved;
        }

        private void SetPlanActions(bool enabled)
        {
            _saveVersionButton.IsEnabled = enabled;
            _approvePlanButton.IsEnabled = false;
            _rejectPlanButton.IsEnabled = false;
            _executeButton.IsEnabled = false;
        }

        private void SetResultActions(bool enabled)
        {
            _acceptResultButton.IsEnabled = enabled;
            _rejectResultButton.IsEnabled = enabled;
        }

        private void SetBusy(bool busy, string message)
        {
            _running = busy;
            _tasks.IsEnabled = !busy;
            _taskTitle.IsEnabled = !busy;
            _taskBody.IsEnabled = !busy;
            _generateButton.IsEnabled = !busy && SelectedTask != null;
            _saveVersionButton.IsEnabled = !busy && _plan != null;
            _approvePlanButton.IsEnabled = !busy && _plan != null && _plan.Status == "DRAFT";
            _rejectPlanButton.IsEnabled = !busy && _plan != null && _plan.Status == "DRAFT";
            _executeButton.IsEnabled = !busy && _plan != null && _plan.Status == "APPROVED";
            _cancelButton.IsEnabled = busy;
            if (!string.IsNullOrEmpty(message)) _status.Text = message;
        }

        private static void ShowError(string title, Exception ex)
        {
            MessageBox.Show(title + Environment.NewLine + ex.Message, "H-Orchestra Code Studio",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal sealed class WorkflowTaskChoice
    {
        public string Id { get; }
        public string Title { get; }
        public string Body { get; }
        public string Status { get; }
        public string Display => Title + " · " + Status;
        public WorkflowTaskChoice(JObj row)
        {
            Id = row.Str("task_id");
            Title = row.Str("title");
            Body = row.Str("body", "");
            Status = row.Str("status");
        }
    }

    internal sealed class PlanStepView
    {
        public string Id { get; }
        public string Title { get; }
        public string Role { get; }
        public string DependsOn { get; }
        public string Files { get; }
        public string Acceptance { get; }
        public PlanStepView(PlanStep s)
        {
            Id = s.Id; Title = s.Title; Role = s.Role;
            DependsOn = string.Join(", ", s.DependsOn);
            Files = string.Join(", ", s.Files);
            Acceptance = s.Acceptance;
        }
    }

    internal sealed class PatchHistoryItem
    {
        public string PatchId { get; }
        public string Status { get; }
        public string Risk { get; }
        public string Author { get; }
        public int Files { get; }
        public string Paths { get; }
        public PatchHistoryItem(Patch patch)
        {
            PatchId = patch.Id; Status = patch.Status; Risk = patch.Risk;
            Author = patch.AuthorProvider ?? patch.AgentId ?? "—";
            Files = patch.Files.Count;
            Paths = string.Join(", ", patch.Files.Select(f => f.Target));
        }
    }

    /// <summary>Модальный fail-closed approval patch: закрытие окна или ошибка UI означает отказ.</summary>
    public sealed class WpfPatchApprover : IPatchApprover
    {
        private readonly StudioHost _host;
        private readonly Window _owner;
        public WpfPatchApprover(StudioHost host, Window owner)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _owner = owner;
        }

        public async Task<bool> ApproveAsync(OperationContext c, Patch patch, string title, List<ReviewPass> reviews)
        {
            bool approve = false;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                try
                {
                    approve = await dispatcher.InvokeAsync(() => ShowApproval(patch, title, reviews)).Task.ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    _host.Log.Error("studio", "patch-approval", "patch.approval_dialog_failed", c, ex);
                    approve = false;
                }
            }

            if (patch.Status == "PROPOSED")
            {
                if (approve) _host.Patches.Approve(c, patch, Environment.UserName);
                else _host.Patches.Reject(c, patch, Environment.UserName);
            }
            return approve;
        }

        private bool ShowApproval(Patch patch, string title, List<ReviewPass> reviews)
        {
            var diff = _host.Patches.SelectedUnifiedDiff(patch) ?? "";
            if (diff.Length > 300000) diff = diff.Substring(0, 300000) + Environment.NewLine + "[diff усечён до 300 КБ]";
            var summary = new StringBuilder();
            summary.AppendLine("Задача: " + (title ?? "—"));
            summary.AppendLine("Patch: " + patch.Id);
            summary.AppendLine("Риск: " + patch.Risk);
            summary.AppendLine("Автор: " + (patch.AuthorProvider ?? patch.AgentId ?? "—"));
            summary.AppendLine("Файлы: " + string.Join(", ", patch.Files.Select(f => f.Action + " " + f.Target)));
            summary.AppendLine("Причины риска: " + (patch.RiskReasons.Count == 0 ? "нет" : string.Join("; ", patch.RiskReasons)));
            summary.AppendLine("SHA-256 версии: " + patch.ContentHash);
            summary.AppendLine();
            summary.AppendLine("РЕВЬЮ:");
            foreach (var r in reviews ?? new List<ReviewPass>())
            {
                summary.AppendLine(r.Reviewer + " / " + r.Aspect + " / " + r.State + (r.Error == null ? "" : " — " + r.Error));
                foreach (var f in r.Findings)
                    summary.AppendLine("  [" + f.Severity + "/" + f.Status + "] " + (f.File ?? "—") + ":" + f.LineFrom + " " + f.Rationale +
                                       (string.IsNullOrWhiteSpace(f.Evidence) ? "" : Environment.NewLine + "    Доказательство: " + f.Evidence));
            }
            if (reviews == null || reviews.Count == 0) summary.AppendLine("NOT TESTED: для этого patch ревью в данном окне не передано.");

            var dialog = new Window
            {
                Title = "Подтверждение изменений · " + patch.Id,
                Width = 1040, Height = 760, MinWidth = 820, MinHeight = 560,
                WindowStartupLocation = _owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.CanResize,
                Background = new SolidColorBrush(Color.FromRgb(22, 30, 44)),
                Foreground = Brushes.White
            };
            if (_owner != null) dialog.Owner = _owner;

            var layout = new DockPanel { Margin = new Thickness(12), LastChildFill = true };
            var header = new TextBox
            {
                Text = summary.ToString(), IsReadOnly = true, AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap, Height = 180, Margin = new Thickness(0, 0, 0, 8),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            DockPanel.SetDock(header, Dock.Top);
            layout.Children.Add(header);

            var tabs = new TabControl();
            var diffBox = new TextBox
            {
                Text = diff, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            tabs.Items.Add(new TabItem { Header = "Unified diff", Content = diffBox });
            var reviewBox = new TextBox
            {
                Text = summary.ToString(), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            tabs.Items.Add(new TabItem { Header = "Ревью и риски", Content = reviewBox });
            layout.Children.Add(tabs);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var reject = new Button { Content = "Отклонить", MinWidth = 120, Margin = new Thickness(4), IsCancel = true };
            var approve = new Button { Content = "Утвердить patch и разрешить применение", MinWidth = 280, Margin = new Thickness(4) };
            reject.Click += (s, e) => dialog.DialogResult = false;
            approve.Click += (s, e) => dialog.DialogResult = true;
            buttons.Children.Add(reject);
            buttons.Children.Add(approve);
            DockPanel.SetDock(buttons, Dock.Bottom);
            layout.Children.Add(buttons);
            dialog.Content = layout;
            return dialog.ShowDialog() == true;
        }
    }
}
