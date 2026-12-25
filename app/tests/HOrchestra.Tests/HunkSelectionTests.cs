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
                var p = e.Propose(c, "deepseek",
                    Env.Edit("many.txt", "line-2", "LINE-2"),
                    Env.Edit("many.txt", "line-48", "LINE-48"));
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
                var result = e.Read("many.txt");
                Check.True(result.Contains("line-2") && !result.Contains("LINE-2"), "первый hunk не изменён");
                Check.True(result.Contains("LINE-48") && !result.Contains("line-48"), "второй hunk применён");
            }
        }

        [Case("DIFF-01", "Построчный выбор в новом файле создаёт файл только из утверждённых hunks")]
        public static async Task PartialCreate()
        {
            using (var e = new Env())
            {
                var c = e.Ctx();
                var content = "alpha\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\nbeta\n";
                var p = e.Propose(c, "qwen", Env.New("new.txt", content));
                var hunks = e.Host.Patches.Hunks(p.Files.Single());
                Check.Eq(2, hunks.Count, "два независимых блока create");
                e.Host.Patches.SetSelection(p, "new.txt", null, 0, false);
                p = e.Host.Patches.Get(p.Id);
                e.Host.Patches.Approve(c, p, "tester");
                await e.Host.Patches.ApplyAsync(c, p);
                var actual = e.Read("new.txt");
                Check.True(!actual.Contains("alpha") && actual.Contains("beta"), "создан файл только из выбранного hunk");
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
