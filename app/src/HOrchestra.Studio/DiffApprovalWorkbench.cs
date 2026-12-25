using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HOrchestra.Core;
using HOrchestra.Hods;

namespace HOrchestra.Studio
{
    /// <summary>Построчный выбор изменений. Все решения сохраняются в PatchManager и входят в ContentHash.</summary>
    public sealed class DiffApprovalWorkbench : UserControl
    {
        private readonly StudioHost _host;
        private readonly Project _project;
        private readonly DataGrid _patches = new DataGrid();
        private readonly StackPanel _filePanel = new StackPanel();
        private readonly TextBox _diff = new TextBox();
        private readonly TextBlock _status = new TextBlock();
        private readonly Button _apply = new Button();
        private string _selectedPatchId;
        internal bool HasExpectedControls { get; private set; }

        public DiffApprovalWorkbench(StudioHost host, Project project)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _project = project;
            Content = BuildContent();
            HasExpectedControls = _patches != null && _filePanel != null && _diff != null && _apply != null;
            RefreshPatches();
        }

        private UIElement BuildContent()
        {
            var root = new StackPanel { Margin = new Thickness(2) };
            if (_project == null)
            {
                root.Children.Add(Card("Diff / Approval", "Выберите проект."));
                return root;
            }

            root.Children.Add(Card("Построчный Diff / Approval",
                "Отметьте каждый файл и каждый hunk, который должен попасть в проект. Выбранный набор фиксируется хешем, затем проходит независимое ревью, явное подтверждение пользователя, checkpoint и проверку целостности при записи."));
            _patches.AutoGenerateColumns = true;
            _patches.IsReadOnly = true;
            _patches.CanUserAddRows = false;
            _patches.Height = 190;
            _patches.Margin = new Thickness(3);
            _patches.SelectionChanged += (s, e) =>
            {
                var row = _patches.SelectedItem as PatchHistoryItem;
                _selectedPatchId = row?.PatchId;
                RenderPatch();
            };
            root.Children.Add(Section("Предложения изменений"));
            root.Children.Add(_patches);
            _status.Margin = new Thickness(4, 6, 4, 6);
            _status.TextWrapping = TextWrapping.Wrap;
            root.Children.Add(_status);
            root.Children.Add(Section("Файлы и отдельные фрагменты"));
            var fileScroll = new ScrollViewer
            {
                Height = 340, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _filePanel
            };
            root.Children.Add(fileScroll);
            root.Children.Add(Section("Полный unified diff"));
            _diff.IsReadOnly = true;
            _diff.AcceptsReturn = true;
            _diff.TextWrapping = TextWrapping.NoWrap;
            _diff.FontFamily = new FontFamily("Consolas");
            _diff.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _diff.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            _diff.Height = 290;
            _diff.Margin = new Thickness(3);
            root.Children.Add(_diff);
            _apply.Content = "Провести ревью, запросить подтверждение и применить";
            _apply.Margin = new Thickness(3, 8, 3, 8);
            _apply.Padding = new Thickness(12, 6, 12, 6);
            _apply.HorizontalAlignment = HorizontalAlignment.Left;
            _apply.IsEnabled = false;
            _apply.Click += ApplySelected_Click;
            root.Children.Add(_apply);
            return root;
        }

        private void RefreshPatches()
        {
            if (_project == null) return;
            var rows = _host.Patches.ForProject(_project.Id).Select(p => new PatchHistoryItem(p)).ToList();
            _patches.ItemsSource = rows;
            var selected = rows.FirstOrDefault(x => x.PatchId == _selectedPatchId) ?? rows.FirstOrDefault();
            _patches.SelectedItem = selected;
            _selectedPatchId = selected?.PatchId;
            RenderPatch();
        }

        private void RenderPatch()
        {
            _filePanel.Children.Clear();
            var patch = _selectedPatchId == null ? null : _host.Patches.Get(_selectedPatchId);
            if (patch == null)
            {
                _diff.Clear();
                _status.Text = "Выберите patch.";
                _apply.IsEnabled = false;
                return;
            }

            var ready = patch.Status == "PROPOSED";
            _status.Text = "Patch: " + patch.Id + " · статус " + patch.Status + " · риск " + patch.Risk +
                           "\nSHA-256: " + patch.ContentHash +
                           "\nУтверждение доступно только для PROPOSED. Для уже выбранных файлов/hunks повторное решение формирует новый ContentHash.";
            _diff.Text = _host.Patches.UnifiedDiff(patch);
            _apply.IsEnabled = ready && _host.Patches.HasSelectedChanges(patch);
            foreach (var file in patch.Files)
            {
                var card = new StackPanel { Margin = new Thickness(6, 4, 6, 8) };
                var fileCheck = new CheckBox
                {
                    Content = file.Action.ToUpperInvariant() + " · " + file.Target +
                              (file.Binary ? " · binary" : ""),
                    IsChecked = file.Accepted, IsEnabled = ready,
                    FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 3, 2, 5)
                };
                fileCheck.Checked += (s, e) => ChangeFileSelection(patch.Id, file.Path, true);
                fileCheck.Unchecked += (s, e) => ChangeFileSelection(patch.Id, file.Path, false);
                card.Children.Add(fileCheck);

                var hunks = file.Action == "delete" || file.Action == "rename" || file.Binary
                    ? new List<Hunk>() : _host.Patches.Hunks(file);
                if (hunks.Count > 0 && ready)
                {
                    var actions = new WrapPanel();
                    var acceptAll = SmallButton("Выбрать все hunks", (s, e) => SetAllHunks(patch.Id, file.Path, true));
                    var rejectAll = SmallButton("Отклонить все hunks", (s, e) => SetAllHunks(patch.Id, file.Path, false));
                    actions.Children.Add(acceptAll);
                    actions.Children.Add(rejectAll);
                    card.Children.Add(actions);
                }

                for (int i = 0; i < hunks.Count; i++)
                {
                    int hunkIndex = i;
                    var hunk = hunks[i];
                    var lines = string.Join(Environment.NewLine, hunk.Lines.Select(l =>
                        l.Kind + " " + (l.OldNo > 0 ? l.OldNo.ToString().PadLeft(5) : "     ") +
                        (l.NewNo > 0 ? "/" + l.NewNo.ToString().PadRight(5) : "") + " " + l.Text));
                    if (lines.Length > 14000) lines = lines.Substring(0, 14000) + Environment.NewLine + "[фрагмент усечён в представлении]";
                    var hunkBox = new StackPanel { Margin = new Thickness(18, 3, 2, 5) };
                    var hunkCheck = new CheckBox
                    {
                        Content = hunk.Header + " · +" + hunk.Lines.Count(x => x.Kind == '+') +
                                  " / -" + hunk.Lines.Count(x => x.Kind == '-'),
                        IsChecked = !file.RejectedHunks.Contains(i),
                        IsEnabled = ready && file.Accepted,
                        Margin = new Thickness(2)
                    };
                    hunkCheck.Checked += (s, e) => ChangeHunkSelection(patch.Id, file.Path, hunkIndex, true);
                    hunkCheck.Unchecked += (s, e) => ChangeHunkSelection(patch.Id, file.Path, hunkIndex, false);
                    hunkBox.Children.Add(hunkCheck);
                    hunkBox.Children.Add(new TextBox
                    {
                        Text = lines, IsReadOnly = true, AcceptsReturn = true,
                        TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"),
                        FontSize = 11, Height = Math.Min(150, Math.Max(48, lines.Count(c => c == '\n') * 15 + 28)),
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Margin = new Thickness(18, 2, 2, 2)
                    });
                    card.Children.Add(hunkBox);
                }

                if (file.Action == "delete" || file.Action == "rename" || file.Binary)
                    card.Children.Add(new TextBlock
                    {
                        Text = "Для этой операции применимо только решение на уровне файла.",
                        Margin = new Thickness(20, 2, 2, 5), Foreground = Brushes.DarkOrange
                    });
                _filePanel.Children.Add(new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromRgb(65, 78, 98)),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6), Margin = new Thickness(2), Child = card
                });
            }
            _status.Text += "\nВыбрано: " + patch.Files.Count(_ => _.Accepted) + " файлов; применяемых изменений: " +
                            (patch.Status == "PROPOSED" ? patch.Files.Sum(f => _host.Patches.Hunks(f).Count(h => h.Accepted)) : 0) +
                            "\nВыбранный diff (для ревью):\n" + _host.Patches.SelectedUnifiedDiff(patch);
        }

        private void ChangeFileSelection(string patchId, string path, bool accepted)
        {
            try
            {
                var patch = _host.Patches.Get(patchId);
                if (patch != null && patch.Status == "PROPOSED")
                    _host.Patches.SetSelection(patch, path, accepted);
                RenderPatch();
            }
            catch (Exception ex) { ShowError("Выбор файла", ex); }
        }

        private void ChangeHunkSelection(string patchId, string path, int index, bool accepted)
        {
            try
            {
                var patch = _host.Patches.Get(patchId);
                if (patch != null && patch.Status == "PROPOSED")
                    _host.Patches.SetSelection(patch, path, null, index, accepted);
                RenderPatch();
            }
            catch (Exception ex) { ShowError("Выбор hunk", ex); }
        }

        private void SetAllHunks(string patchId, string path, bool accepted)
        {
            try
            {
                var patch = _host.Patches.Get(patchId);
                var file = patch?.Files.FirstOrDefault(f => f.Path == path);
                if (patch == null || file == null || patch.Status != "PROPOSED") return;
                if (!file.Accepted) _host.Patches.SetSelection(patch, path, true);
                int count = _host.Patches.Hunks(file).Count;
                for (int i = 0; i < count; i++)
                {
                    patch = _host.Patches.Get(patchId);
                    _host.Patches.SetSelection(patch, path, null, i, accepted);
                }
                RenderPatch();
            }
            catch (Exception ex) { ShowError("Выбор hunks", ex); }
        }

        private async void ApplySelected_Click(object sender, RoutedEventArgs e)
        {
            var patch = _selectedPatchId == null ? null : _host.Patches.Get(_selectedPatchId);
            if (patch == null || patch.Status != "PROPOSED") return;
            var answer = MessageBox.Show(Window.GetWindow(this),
                "Запустить независимое ревью и открыть окно утверждения для выбранных файлов и hunks?\n\n" +
                "После утверждения запись будет защищена checkpoint и проверкой базовых хешей.",
                "Применение выбранных изменений", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;

            var ctx = _host.NewOperation(_project, AutonomyMode.Supervised).ForTask(patch.TaskId);
            _host.Projects.StartOperation(ctx, "patch-review-apply");
            _apply.IsEnabled = false;
            try
            {
                var reviews = await _host.Reviews.ReviewAsync(ctx, _project, patch,
                    string.Join(Environment.NewLine, patch.Requirements) + Environment.NewLine + patch.Rationale);
                patch = _host.Patches.Get(patch.Id);
                bool approved = await new WpfPatchApprover(_host, Window.GetWindow(this))
                    .ApproveAsync(ctx, patch, "Diff / Approval · " + patch.Id, reviews);
                if (approved)
                {
                    await _host.Patches.ApplyAsync(ctx, patch, _project.Policy);
                    _status.Text = "APPLIED: " + patch.Id + " · checkpoint " + patch.CheckpointId;
                    _host.Projects.FinishOperation(ctx, "APPLIED", _status.Text);
                }
                else
                {
                    _status.Text = "REJECTED: " + patch.Id + ". Файлы проекта не менялись.";
                    _host.Projects.FinishOperation(ctx, "REJECTED", _status.Text);
                }
            }
            catch (Exception ex)
            {
                _host.Projects.FinishOperation(ctx, "FAILED", ex.Message);
                ShowError("Patch не применён", ex);
                _status.Text = "FAIL: " + ex.Message;
            }
            finally { RefreshPatches(); }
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

        private static Button SmallButton(string text, RoutedEventHandler click)
        {
            var b = new Button { Content = text, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(2) };
            b.Click += click;
            return b;
        }

        private static void ShowError(string title, Exception ex)
        {
            MessageBox.Show(title + Environment.NewLine + ex.Message, "H-Orchestra Code Studio",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}