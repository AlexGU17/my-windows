using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HOrchestra.Hods;

namespace HOrchestra.Tests
{
    public static class HunkSelectionTests
    {
        [Case("DIFF-01,E2E-11", "Выбор hunks сохраняется, ограничивает diff и применяет только отмеченные строки")]
        public static async Task PartialHunkApply()
        {
            var source = string.Join("\n", Enumerable.Range(1, 50).Select(i => "line-" + i)) + "\n";
            using (var e = new Env(false, "many.txt", source))
            {
                var c = e.Ctx();
                var edit = new EditRequest { Path = "many.txt", Action = "update" };
                edit.Edits.Add(new KeyValuePair<string, string>("line-2\n", "LINE-2\n"));
                edit.Edits.Add(new KeyValuePair<string, string>("line-48\n", "LINE-48\n"));
                var p = e.Propose(c, "deepseek", edit);
                var f = p.Files.Single();
                var hunks = e.Host.Patches.Hunks(f);
                Check.Eq(2, hunks.Count, "независимые hunks");
                e.Host.Patches.SetSelection(p, "many.txt", null, 0, false);
                p = e.Host.Patches.Get(p.Id);
                var selected = e.Host.Patches.SelectedUnifiedDiff(p);
                Check.True(!selected.Contains("LINE-2") && selected.Contains("LINE-48"), "selected diff");
                Check.True(p.Files.Single().RejectedHunks.Contains(0), "отклонённый hunk сохранён");
                e.Host.Patches.Approve(c, p, "tester");
                await e.Host.Patches.ApplyAsync(c, p);
                var resultLines = e.Read("many.txt").Split(new[] { '\n' }, StringSplitOptions.None);
                Check.True(resultLines.Contains("line-2") && !resultLines.Contains("LINE-2"), "первый hunk не изменён");
                Check.True(resultLines.Contains("LINE-48") && !resultLines.Contains("line-48"), "второй hunk применён");
            }
        }

        [Case("DIFF-01", "Patch без выбранных файлов или hunks нельзя утвердить")]
        public static void RejectEmptySelection()
        {
            using (var e = new Env(false, "a.txt", "alpha\n"))
            {
                var c = e.Ctx();
                var p = e.Propose(c, "qwen", Env.Edit("a.txt", "alpha", "ALPHA"));
                var count = e.Host.Patches.Hunks(p.Files.Single()).Count;
                for (int i = 0; i < count; i++)
                    e.Host.Patches.SetSelection(p, "a.txt", null, i, false);
                p = e.Host.Patches.Get(p.Id);
                Check.Throws<InvalidOperationException>(() => e.Host.Patches.Approve(c, p, "tester"), "ни один hunk не выбран");
                Check.Eq("PROPOSED", e.Host.Patches.Get(p.Id).Status);
            }
        }

        [Case("E2E-12,DIFF-02", "Конфликтующие варианты разрешаются отдельным patch от текущей базы после независимого ревью и approval")]
        public static async Task ManualConflictResolution()
        {
            using (var e = new Env(false, "src.cs", "public class Calc { public int Add(int a, int b) { return a + b; } }\n"))
            {
                e.Consent();
                var taskId = e.Host.Projects.CreateTask(e.P.Id, "Разрешить конфликт", "Выбрать итоговую реализацию Calc.Add.");
                var ctx = e.Ctx().ForTask(taskId);
                var left = e.Propose(ctx, "deepseek", Env.Edit("src.cs", "return a + b;", "return a - b;"));
                var right = e.Propose(ctx, "qwen", Env.Edit("src.cs", "return a + b;", "return a * b;"));
                var combined = e.Host.Patches.Integrate(ctx, new[] { left, right }, out var conflicts);
                Check.True(combined == null && conflicts.Count == 1 && conflicts[0].Path == "src.cs", "integration stops on conflict");
                Check.True(e.Read("src.cs").Contains("return a + b;"), "source file untouched before resolution");

                e.Llm.Handler = c => Env.NoFindings;
                var resolution = await e.Host.Patches.ProposeAsync(ctx, new[]
                {
                    new EditRequest
                    {
                        Path = "src.cs", Action = "update",
                        Content = "public class Calc { public int Add(int a, int b) { return a + b + 1; } }\n"
                    }
                }, "user:test", "Ручное объединение двух вариантов",
                    new[] { "conflict-resolution:src.cs", "sources:" + left.Id + "," + right.Id });
                var passes = await e.Host.Reviews.ReviewAsync(ctx, e.P, resolution, "Ручное разрешение конфликта src.cs");
                Check.True(passes.Count > 0 && passes.All(p => p.State == "COMPLETED"), "independent review completes");
                e.Host.Patches.Approve(ctx, resolution, "tester");
                await e.Host.Patches.ApplyAsync(ctx, resolution, e.P.Policy);
                Check.True(e.Read("src.cs").Contains("return a + b + 1;"), "manual resolution applied");
                Check.Eq("PROPOSED", e.Host.Patches.Get(left.Id).Status, "left candidate preserved");
                Check.Eq("PROPOSED", e.Host.Patches.Get(right.Id).Status, "right candidate preserved");
                Check.True(e.Host.Patches.Get(resolution.Id).Requirements.Contains("conflict-resolution:src.cs"), "resolution linked to conflict path");
            }
        }

        [Case("REVIEW-01", "История проходов ревью хранит успешные и NOT TESTED результаты без findings")]
        public static async Task ReviewPassHistory()
        {
            using (var e = new Env(false, "src.txt", "hello\n"))
            {
                e.Consent();
                var p = e.Propose(e.Ctx(), "deepseek", Env.Edit("src.txt", "hello", "HELLO"));
                e.Llm.Handler = c => Env.NoFindings;
                var passes = await e.Host.Reviews.ReviewAsync(e.Ctx(), e.P, p, "проверить patch");
                var stored = e.Host.Reviews.Passes(p.Id);
                Check.Eq(passes.Count, stored.Count, "проходы ревью восстановимы");
                Check.True(stored.All(x => x.State == "COMPLETED" && x.PatchHash == p.ContentHash), "хеши и статусы ревью сохранены");
                Check.Eq(0, e.Host.Reviews.Findings(p.Id).Count, "нет фиктивных findings");
            }
        }
    }
}
