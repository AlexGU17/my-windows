using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HOrchestra.Core;
using HOrchestra.Hods;

namespace HOrchestra.Studio
{
    /// <summary>Самостоятельное рабочее место независимого ревью, findings, waiver и повторной проверки.</summary>
    public sealed class CodeReviewWorkbench : UserControl
    {
        private readonly StudioHost _host;
        private readonly Project _project;
        private readonly DataGrid _patches = new DataGrid();
        private readonly DataGrid _passes = new DataGrid();
        private readonly DataGrid _findings = new DataGrid();
        private readonly DataGrid _fixes = new DataGrid();
        private readonly TextBox _details = new TextBox();
        private readonly TextBlock _status = new TextBlock();
        internal bool HasExpectedControls { get; private set; }

        public CodeReviewWorkbench(StudioHost host, Project project)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _project = project;
            Content = BuildContent();
            HasExpectedControls = _patches != null && _passes != null && _findings != null && _fixes != null;
            RefreshPatches();
        }

        private UIElement BuildContent()
        {
            var root = new StackPanel { Margin = new Thickness(2) };
            if (_project == null)
            {
                root.Children.Add(Card("Code Review", "Выберите проект."));
                return root;
            }

            root.Children.Add(Card("Независимое ревью",
                "Каждый проход сохраняется с reviewer, aspect, state и SHA-256 проверенной версии patch. Автор patch исключается из числа рецензентов. Отсутствующее ревью не превращается в PASS."));
            root.Children.Add(Section("Предложения проекта"));
            ConfigureGrid(_patches, 160);
            _patches.SelectionChanged += (s, e) => LoadSelectedPatch();
            root.Children.Add(_patches);
            var buttons = new WrapPanel();
            buttons.Children.Add(Button("Запустить независимое ревью", RunReview_Click));
            buttons.Children.Add(Button("Обновить", (s, e) => RefreshPatches()));
            root.Children.Add(buttons);

            root.Children.Add(Section("Проходы ревью"));
            ConfigureGrid(_passes, 130);
            root.Children.Add(_passes);
            root.Children.Add(Section("Замечания / findings"));
            ConfigureGrid(_findings, 180);
            _findings.SelectionChanged += (s, e) => ShowFinding();
            root.Children.Add(_findings);

            _details.IsReadOnly = true;
            _details.AcceptsReturn = true;
            _details.TextWrapping = TextWrapping.Wrap;
            _details.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _details.Height = 130;
            _details.Margin = new Thickness(3);
            root.Children.Add(_details);

            root.Children.Add(Section("Patch для повторной проверки устранения замечания"));
            ConfigureGrid(_fixes, 130);
            root.Children.Add(_fixes);
            var decisions = new WrapPanel();
            decisions.Children.Add(Button("Повторно проверить выбранное замечание", RecheckFinding_Click));
            decisions.Children.Add(Button("Оставить замечание без исправления (waive)", WaiveFinding_Click));
            root.Children.Add(decisions);
            _status.Margin = new Thickness(4, 8, 4, 8);
            _status.TextWrapping = TextWrapping.Wrap;
            root.Children.Add(_status);
            return root;
        }

        private static void ConfigureGrid(DataGrid grid, double height)
        {
            grid.AutoGenerateColumns = true;
            grid.IsReadOnly = true;
            grid.CanUserAddRows = false;
            grid.Height = height;
            grid.Margin = new Thickness(3);
        }

        private void RefreshPatches(string selectedId = null)
        {
            if (_project == null) return;
            var rows = _host.Patches.ForProject(_project.Id).Select(p => new PatchHistoryItem(p)).ToList();
            _patches.ItemsSource = rows;
            _patches.SelectedItem = rows.FirstOrDefault(x => x.PatchId == (selectedId ?? SelectedPatch?.PatchId)) ?? rows.FirstOrDefault();
            _fixes.ItemsSource = rows;
            LoadSelectedPatch();
        }

        private PatchHistoryItem SelectedPatch => _patches.SelectedItem as PatchHistoryItem;
        private FindingView SelectedFinding => _findings.SelectedItem as FindingView;
        private PatchHistoryItem SelectedFix => _fixes.SelectedItem as PatchHistoryItem;

        private void LoadSelectedPatch()
        {
            var patch = SelectedPatch == null ? null : _host.Patches.Get(SelectedPatch.PatchId);
            if (patch == null)
            {
                _passes.ItemsSource = null;
                _findings.ItemsSource = null;
                _details.Clear();
                return;
            }
            _passes.ItemsSource = _host.Reviews.Passes(patch.Id).Select(x => new ReviewPassView(x)).ToList();
            _findings.ItemsSource = _host.Reviews.Findings(patch.Id).Select(x => new FindingView(x)).ToList();
            _details.Text = "Patch " + patch.Id + " · " + patch.Status + " · " + patch.Risk +
                            "\nContentHash: " + patch.ContentHash +
                            "\nПроверенных проходов: " + _host.Reviews.Passes(patch.Id).Count +
                            "\nВывод ревью относится к зафиксированному хешу, показанному выше.";
        }

        private void ShowFinding()
        {
            var item = SelectedFinding;
            if (item == null) { _details.Clear(); return; }
            _details.Text = "[" + item.Severity + "/" + item.Status + "] " + item.File + ":" + item.LineFrom +
                            "\nReviewer: " + item.Reviewer + " · " + item.Aspect +
                            "\nКатегория: " + item.Category +
                            "\nОбоснование: " + item.Rationale +
                            "\nДоказательства: " + item.Evidence +
                            "\nВоспроизведение: " + item.Reproduction +
                            "\nПредлагаемое исправление: " + item.Fix +
                            "\nРешение: " + item.Resolution;
        }

        private async void RunReview_Click(object sender, RoutedEventArgs e)
        {
            var row = SelectedPatch;
            var patch = row == null ? null : _host.Patches.Get(row.PatchId);
            if (patch == null) { _status.Text = "Выберите patch."; return; }
            var ctx = _host.NewOperation(_project, AutonomyMode.Supervised).ForTask(patch.TaskId);
            _host.Projects.StartOperation(ctx, "independent-code-review");
            _status.Text = "Запускаю независимое ревью patch " + patch.Id + "…";
            try
            {
                var passes = await _host.Reviews.ReviewAsync(ctx, _project, patch,
                    string.Join(Environment.NewLine, patch.Requirements) + Environment.NewLine + patch.Rationale);
                var degraded = passes.Any(x => x.State != "COMPLETED");
                _host.Projects.FinishOperation(ctx, degraded ? "PARTIAL" : "COMPLETED", "Review passes: " + passes.Count);
                _status.Text = "Проходов сохранено: " + passes.Count + ". Статус: " + (degraded ? "PARTIAL" : "COMPLETED") + ". NOT TESTED/FAILED остаются видимыми.";
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                ShowError("Code Review", ex);
                _status.Text = "FAIL: " + ex.Message;
            }
            LoadSelectedPatch();
        }

        private async void RecheckFinding_Click(object sender, RoutedEventArgs e)
        {
            var finding = SelectedFinding;
            var patchRow = SelectedPatch;
            var fixRow = SelectedFix;
            if (finding == null || fixRow == null) { _status.Text = "Выберите finding и patch-кандидат для проверки."; return; }
            var fix = _host.Patches.Get(fixRow.PatchId);
            var answer = MessageBox.Show(Window.GetWindow(this),
                "Передать выбранному независимому рецензенту finding и diff patch " + fix.Id +
                " для проверки устранения замечания?\n\nПроверка не применяет patch и не изменяет файлы.",
                "Повторная проверка", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            var ctx = _host.NewOperation(_project, AutonomyMode.Supervised).ForTask(patchRow == null ? fix.TaskId : _host.Patches.Get(patchRow.PatchId)?.TaskId);
            _host.Projects.StartOperation(ctx, "review-recheck");
            try
            {
                bool verified = await _host.Reviews.RecheckAsync(ctx, _project,
                    _host.Reviews.Findings(finding.PatchId).First(x => x.Id == finding.Id), fix);
                _host.Projects.FinishOperation(ctx, verified ? "VERIFIED" : "NEEDS_RECHECK",
                    "Finding " + finding.Id + " · patch " + fix.Id);
                _status.Text = verified ? "Finding VERIFIED." : "Finding остался открытым / повторная проверка не завершена.";
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                ShowError("Повторная проверка", ex);
            }
            LoadSelectedPatch();
        }

        private void WaiveFinding_Click(object sender, RoutedEventArgs e)
        {
            var item = SelectedFinding;
            if (item == null) { _status.Text = "Выберите finding."; return; }
            var reason = AskReason(item);
            if (reason == null) return;
            var answer = MessageBox.Show(Window.GetWindow(this),
                "Зафиксировать отказ от исправления?\n\n" + item.Severity + " · " + item.File + "\n" + reason,
                "Waive finding", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            var patch = _host.Patches.Get(item.PatchId);
            var ctx = _host.NewOperation(_project, AutonomyMode.Supervised).ForTask(patch?.TaskId);
            _host.Projects.StartOperation(ctx, "review-waive");
            try
            {
                var finding = _host.Reviews.Findings(item.PatchId).First(x => x.Id == item.Id);
                _host.Reviews.Waive(ctx, finding, Environment.UserName, reason);
                _host.Projects.FinishOperation(ctx, "WAIVED", item.Id);
                _status.Text = "WAIVED: решение пользователя записано в журнал аудита. Quality Gate пересчитывается при следующей оценке.";
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                ShowError("Waive finding", ex);
            }
            LoadSelectedPatch();
        }

        private string AskReason(FindingView finding)
        {
            var dialog = new Window
            {
                Title = "Причина принятия риска",
                Width = 560, Height = 260, ResizeMode = ResizeMode.CanResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                Background = new SolidColorBrush(Color.FromRgb(22, 30, 44)),
                Foreground = Brushes.White
            };
            var root = new StackPanel { Margin = new Thickness(12) };
            root.Children.Add(new TextBlock
            {
                Text = "Для документирования решения требуется причина не короче 10 символов.\n" +
                       finding.Severity + " · " + finding.File + ":" + finding.LineFrom,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3)
            });
            var reason = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 95, Margin = new Thickness(3) };
            root.Children.Add(reason);
            var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var ok = new Button { Content = "Продолжить", MinWidth = 110, Margin = new Thickness(3) };
            var cancel = new Button { Content = "Отмена", MinWidth = 90, Margin = new Thickness(3), IsCancel = true };
            ok.Click += (s, e) =>
            {
                if (reason.Text.Trim().Length < 10)
                {
                    MessageBox.Show(dialog, "Укажите причину не короче 10 символов.", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                dialog.DialogResult = true;
            };
            cancel.Click += (s, e) => dialog.DialogResult = false;
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);
            dialog.Content = root;
            return dialog.ShowDialog() == true ? reason.Text.Trim() : null;
        }

        private static UIElement Section(string text) => new TextBlock
        {
            Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 10, 4, 5)
        };

        private static Border Card(string title, string body)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
            return new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(65, 78, 98)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10), Margin = new Thickness(3, 5, 3, 8), Child = panel
            };
        }

        private static Button Button(string text, RoutedEventHandler click)
        {
            var b = new Button { Content = text, Margin = new Thickness(3), Padding = new Thickness(10, 5, 10, 5) };
            b.Click += click;
            return b;
        }

        private static void ShowError(string title, Exception ex)
        {
            MessageBox.Show(title + Environment.NewLine + ex.Message, "H-Orchestra Code Studio",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal sealed class ReviewPassView
    {
        public string Reviewer { get; }
        public string Aspect { get; }
        public string State { get; }
        public string PatchHash { get; }
        public ReviewPassView(ReviewPass p)
        {
            Reviewer = p.Reviewer; Aspect = p.Aspect; State = p.State; PatchHash = p.PatchHash;
        }
    }

    internal sealed class FindingView
    {
        public string Id { get; }
        public string PatchId { get; }
        public string Reviewer { get; }
        public string Aspect { get; }
        public string Severity { get; }
        public string Status { get; }
        public string File { get; }
        public int LineFrom { get; }
        public int LineTo { get; }
        public string Category { get; }
        public string Rationale { get; }
        public string Evidence { get; }
        public string Reproduction { get; }
        public string Fix { get; }
        public string Resolution { get; }
        public FindingView(Finding f)
        {
            Id=f.Id; PatchId=f.PatchId; Reviewer=f.Reviewer; Aspect=f.Aspect; Severity=f.Severity; Status=f.Status;
            File=f.File; LineFrom=f.LineFrom; LineTo=f.LineTo; Category=f.Category; Rationale=f.Rationale;
            Evidence=f.Evidence; Reproduction=f.Reproduction; Fix=f.Fix; Resolution=f.Resolution;
        }
    }
}