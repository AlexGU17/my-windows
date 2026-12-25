using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HOrchestra.Core;
using HOrchestra.Hods;

namespace HOrchestra.Studio
{
    /// <summary>
    /// Ручное разрешение конфликтов между patch независимых агентов.
    /// Результат создаётся как новый patch от актуального base; исходные предложения не переписываются.
    /// </summary>
    public sealed class WorkflowConflictPanel : UserControl
    {
        private readonly StudioHost _host;
        private readonly Project _project;
        private readonly ListBox _conflicts = new ListBox();
        private readonly ComboBox _sources = new ComboBox();
        private readonly TextBox _baseText = new TextBox();
        private readonly TextBox _mergeText = new TextBox();
        private readonly TextBlock _status = new TextBlock();
        private readonly Button _resolve = new Button();
        private WorkflowReport _report;
        private PatchConflictView _selectedConflict;
        private ConflictSourceChoice _selectedSource;
        private readonly Dictionary<string, string> _resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal bool HasExpectedControls { get; private set; }

        public WorkflowConflictPanel(StudioHost host, Project project)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _project = project;
            Content = BuildContent();
            HasExpectedControls = _conflicts != null && _sources != null && _mergeText != null && _resolve != null;
            Visibility = Visibility.Collapsed;
        }

        private UIElement BuildContent()
        {
            var root = new StackPanel { Margin = new Thickness(2) };
            root.Children.Add(Section("Разрешение конфликтов"));
            root.Children.Add(Card("Безопасное ручное слияние",
                "Выберите конфликтующий файл и одну из версий агента. Текст можно вручную объединить в редакторе. Будет создан новый patch, привязанный к актуальному базовому хешу, проведён review, после чего потребуется явное подтверждение. Автоматического resume остановленного workflow нет."));
            _conflicts.Height = 90;
            _conflicts.Margin = new Thickness(3);
            _conflicts.DisplayMemberPath = "Display";
            _conflicts.SelectionChanged += (s, e) => LoadConflict();
            root.Children.Add(new TextBlock { Text = "Конфликтующий путь", Margin = new Thickness(4) });
            root.Children.Add(_conflicts);
            _sources.Margin = new Thickness(3);
            _sources.DisplayMemberPath = "Display";
            _sources.SelectionChanged += (s, e) => LoadSource();
            root.Children.Add(new TextBlock { Text = "Вариант исходного patch", Margin = new Thickness(4) });
            root.Children.Add(_sources);

            root.Children.Add(new TextBlock { Text = "Базовая версия до изменений (read-only)", Margin = new Thickness(4, 6, 4, 1) });
            ConfigureText(_baseText, true);
            _baseText.Height = 100;
            root.Children.Add(_baseText);
            root.Children.Add(new TextBlock { Text = "Итоговое содержимое файла", Margin = new Thickness(4, 6, 4, 1) });
            ConfigureText(_mergeText, false);
            _mergeText.Height = 220;
            root.Children.Add(_mergeText);

            _resolve.Content = "Создать resolution patch, проверить и применить";
            _resolve.Margin = new Thickness(3, 7, 3, 4);
            _resolve.Padding = new Thickness(10, 5, 10, 5);
            _resolve.HorizontalAlignment = HorizontalAlignment.Left;
            _resolve.IsEnabled = false;
            _resolve.Click += Resolve_Click;
            root.Children.Add(_resolve);
            _status.TextWrapping = TextWrapping.Wrap;
            _status.Margin = new Thickness(4, 6, 4, 8);
            root.Children.Add(_status);
            return root;
        }

        private static void ConfigureText(TextBox box, bool readOnly)
        {
            box.IsReadOnly = readOnly;
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.NoWrap;
            box.FontFamily = new FontFamily("Consolas");
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.Margin = new Thickness(3);
        }

        public void SetReport(WorkflowReport report)
        {
            _report = report;
            _resolved.Clear();
            var conflicts = report?.Conflicts ?? new List<PatchConflict>();
            if (_project != null && conflicts.Count > 0)
            {
                var applied = _host.Patches.ForProject(_project.Id);
                foreach (var item in conflicts)
                {
                    var requirement = "conflict-resolution:" + item.Path;
                    var resolution = applied.FirstOrDefault(p => p.Status == "APPLIED" && p.Requirements.Contains(requirement));
                    if (resolution != null) _resolved[item.Path] = resolution.Id;
                }
            }
            if (conflicts.Count == 0)
            {
                Visibility = Visibility.Collapsed;
                _conflicts.ItemsSource = null;
                _sources.ItemsSource = null;
                _baseText.Clear();
                _mergeText.Clear();
                _status.Text = "";
                return;
            }

            Visibility = Visibility.Visible;
            RefreshConflictChoices();
            _status.Text = "Конфликтов: " + conflicts.Count + ". Изменения проекта не были автоматически объединены.";
        }

        private void RefreshConflictChoices(string selectedPath = null)
        {
            if (_report == null) return;
            var rows = _report.Conflicts.Select(c => new PatchConflictView(c,
                _resolved.TryGetValue(c.Path, out var resolution) ? resolution : null)).ToList();
            _conflicts.ItemsSource = rows;
            _conflicts.SelectedItem = rows.FirstOrDefault(x => x.Path == selectedPath) ?? rows.FirstOrDefault();
        }

        private void LoadConflict()
        {
            _selectedConflict = _conflicts.SelectedItem as PatchConflictView;
            _selectedSource = null;
            var list = new List<ConflictSourceChoice>();
            if (_selectedConflict != null)
            {
                foreach (var id in _selectedConflict.Ids)
                {
                    var patch = _host.Patches.Get(id);
                    var change = patch?.Files.FirstOrDefault(f =>
                        string.Equals(f.Path, _selectedConflict.Path, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(f.Target, _selectedConflict.Path, StringComparison.OrdinalIgnoreCase));
                    if (patch != null && change != null) list.Add(new ConflictSourceChoice(patch, change));
                }
            }
            _sources.ItemsSource = list;
            _sources.SelectedIndex = list.Count > 0 ? 0 : -1;
            if (list.Count == 0)
            {
                _baseText.Clear();
                _mergeText.Clear();
                _resolve.IsEnabled = false;
                _status.Text = "Исходные patch не найдены. Повторите открытие проекта или проверьте журнал.";
            }
            else LoadSource();

            if (_selectedConflict != null && _resolved.TryGetValue(_selectedConflict.Path, out var resolutionId))
            {
                _resolve.IsEnabled = false;
                _status.Text = "Конфликт уже разрешён patch " + resolutionId +
                               ". Запись подтверждена в истории проекта; повторное применение отключено.";
            }
        }

        private void LoadSource()
        {
            _selectedSource = _sources.SelectedItem as ConflictSourceChoice;
            if (_selectedSource == null) return;
            try
            {
                var change = _selectedSource.Change;
                var baseText = change.BaseHash == null ? null : TextFile.Decode(_host.Blobs.Get(change.BaseHash));
                var proposedText = change.NewHash == null ? null : TextFile.Decode(_host.Blobs.Get(change.NewHash));
                _baseText.Text = baseText?.Text ?? (change.BaseHash == null ? "[Файл отсутствовал до изменений]" : "[Бинарный файл / текст недоступен]");
                _mergeText.Text = proposedText?.Text ?? "";
                bool editableText = change.Action == "create" || change.Action == "update";
                if (proposedText == null && editableText)
                    _mergeText.Text = "[Нельзя вручную редактировать бинарное содержимое]";
                _mergeText.IsReadOnly = !editableText || proposedText == null || proposedText.Text.Length > 2 * 1024 * 1024;
                _resolve.IsEnabled = editableText && !_mergeText.IsReadOnly || change.Action == "delete" || change.Action == "rename";
                _status.Text = "Файл: " + change.Path + " · действие " + change.Action +
                               "\nАвтор: " + (_selectedSource.Patch.AuthorProvider ?? _selectedSource.Patch.AgentId ?? "—") +
                               "\nБазовый хеш: " + (change.BaseHash ?? "(new)") +
                               "\nИзменение пока не применено. Отредактируйте вариант или используйте исходное действие.";
            }
            catch (Exception ex)
            {
                _resolve.IsEnabled = false;
                _status.Text = "Не удалось загрузить вариант: " + ex.Message;
            }
        }

        private async void Resolve_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null || _selectedConflict == null || _selectedSource == null) return;
            var source = _selectedSource;
            var change = source.Change;
            OperationContext operationContext = null;
            bool operationStarted = false;
            bool operationFinished = false;
            try
            {
                var guard = new WorkspaceGuard(_project.Path);
                var full = guard.Resolve(change.Path);
                var currentHash = File.Exists(full) ? Hash.OfFile(full) : null;
                if (currentHash != change.BaseHash)
                    throw new InvalidOperationException("Базовый файл изменился после подготовки конфликтующих patch. Обновите проект и сформируйте новый план; старый конфликт нельзя применять поверх новых данных.");

                EditRequest edit;
                if (change.Action == "delete" || change.Action == "rename")
                {
                    edit = new EditRequest { Path = change.Path, Action = change.Action, NewPath = change.NewPath };
                }
                else
                {
                    var existing = File.Exists(full);
                    edit = new EditRequest
                    {
                        Path = change.Path,
                        Action = existing ? "update" : "create",
                        Content = _mergeText.Text
                    };
                }

                var taskId = _report?.Plan?.TaskId ?? source.Patch.TaskId;
                var ctx = _host.NewOperation(_project, AutonomyMode.Supervised).ForTask(taskId);
                operationContext = ctx;
                _host.Projects.StartOperation(ctx, "conflict-resolution");
                operationStarted = true;
                _resolve.IsEnabled = false;
                try
                {
                    var resolution = await _host.Patches.ProposeAsync(ctx, new[] { edit },
                        "user:" + Environment.UserName,
                        "Ручное разрешение конфликта " + _selectedConflict.Path,
                        new[] { "conflict-resolution:" + _selectedConflict.Path, "sources:" + string.Join(",", _selectedConflict.PatchIds) },
                        source.Patch.StepId);
                    var reviews = await _host.Reviews.ReviewAsync(ctx, _project, resolution,
                        "Разрешение конфликта " + _selectedConflict.Path + Environment.NewLine + resolution.Rationale);
                    bool approved = await new WpfPatchApprover(_host, Window.GetWindow(this))
                        .ApproveAsync(ctx, resolution, "Ручное разрешение конфликта · " + _selectedConflict.Path, reviews);
                    if (approved)
                    {
                        await _host.Patches.ApplyAsync(ctx, resolution, _project.Policy);
                        _resolved[_selectedConflict.Path] = resolution.Id;
                        _host.Projects.FinishOperation(ctx, "APPLIED", "Conflict " + _selectedConflict.Path + " resolved by " + resolution.Id);
                        operationFinished = true;
                        RefreshConflictChoices(_selectedConflict.Path);
                        _status.Text = "Конфликт разрешён. Применён новый patch " + resolution.Id +
                                       "\nИсходные patch сохранены без изменения. Остановленный workflow автоматически не продолжается.";
                    }
                    else
                    {
                        _host.Projects.FinishOperation(ctx, "REJECTED", "Conflict resolution rejected: " + _selectedConflict.Path);
                        operationFinished = true;
                        _status.Text = "Resolution patch отклонён. Исходный файл не изменён.";
                    }
                }
                catch
                {
                    throw;
                }
                finally
                {
                    _resolve.IsEnabled = true;
                    LoadConflict();
                }
            }
            catch (Exception ex)
            {
                if (operationStarted && !operationFinished && operationContext != null)
                {
                    try { _host.Projects.FinishOperation(operationContext, "FAILED", ex.Message); } catch (Exception) { }
                }
                ShowError("Разрешение конфликта", ex);
                _status.Text = "FAIL: " + ex.Message;
                _resolve.IsEnabled = true;
            }
        }

        private static TextBlock Section(string text) => new TextBlock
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

        private static void ShowError(string title, Exception ex)
        {
            MessageBox.Show(title + Environment.NewLine + ex.Message, "H-Orchestra Code Studio",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal sealed class PatchConflictView
    {
        public string Path { get; }
        public string Candidates { get; }
        public string PatchIds { get; }
        public string Resolution { get; }
        public string Display => Path + " · вариантов: " + Candidates + (Resolution == null ? " · OPEN" : " · RESOLVED: " + Resolution);
        internal List<string> Ids { get; }
        public PatchConflictView(PatchConflict conflict, string resolution = null)
        {
            Path = conflict.Path;
            Ids = conflict.PatchIds.ToList();
            Candidates = Ids.Count.ToString();
            PatchIds = string.Join(", ", Ids);
            Resolution = resolution;
        }
    }

    internal sealed class ConflictSourceChoice
    {
        internal Patch Patch { get; }
        internal FileChange Change { get; }
        public string Display => (Patch.AuthorProvider ?? Patch.AgentId ?? "agent") + " · " + Change.Action + " · " + Patch.Id;
        public ConflictSourceChoice(Patch patch, FileChange change) { Patch = patch; Change = change; }
    }
}