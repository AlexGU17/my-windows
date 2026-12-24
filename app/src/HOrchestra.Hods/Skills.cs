using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class Skill
    {
        public string Id, Version = "1.0.0", Name, Description, Owner = "user", Role = "coder", Output = "", Input = ""; public List<string> Tools = new List<string>(), Steps = new List<string>(), Acceptance = new List<string>(); public int MaxSteps = 24; public bool BuiltIn, Trusted;
        public bool Writes => Tools.Contains("propose") || Tools.Contains("run");
        public JObj ToJson() => new JObj { ["skill_id"] = Id, ["version"] = Version, ["name"] = Name, ["description"] = Description, ["owner"] = Owner, ["allowed_roles"] = new List<string> { Role }, ["inputs"] = Input, ["outputs"] = Output, ["tool_allowlist"] = Tools, ["execution_steps"] = Steps, ["acceptance_criteria"] = Acceptance, ["max_steps"] = MaxSteps };
        public string Checksum => Hash.Of(Json.Write(ToJson()));
    }

    /// <summary>Каталог Skills (ТЗ 11): версии неизменяемы, контрольная сумма фиксируется при каждом запуске, сторонний Skill до подтверждения работает только на чтение.</summary>
    public sealed class SkillManager
    {
        private readonly Database _db; private readonly LogManager _log; private readonly AgentRuntime _agents; private readonly string _dir;
        public SkillManager(Database db, LogManager log, AgentRuntime agents, string dir) { _db = db; _log = log; _agents = agents; _dir = dir; }

        private static Skill B(string id, string name, string role, bool write, string input, string output, params string[] steps) => new Skill
        {
            Id = id, Name = name, Role = role, BuiltIn = true, Trusted = true, Owner = "H-Orchestra", Input = input, Output = output, Description = output, Steps = steps.ToList(),
            Tools = (write ? AgentRuntime.AllTools : AgentRuntime.AllTools.Where(t => t != "propose" && t != "run")).ToList(), Acceptance = { "Каждый вывод содержит файл и строку; непроверенное помечено NOT TESTED" }
        };

        /// <summary>Приложение B ТЗ.</summary>
        public static readonly IReadOnlyList<Skill> BuiltIn = new[]
        {
            B("project-audit", "Аудит проекта", "planner", false, "Область проверки", "Состав проекта, карта модулей, замечания, неизвестное", "Изучи структуру, точки входа и сборку", "Определи модули и связи", "Отметь технический долг с файлами и строками", "Перечисли, что выяснить не удалось"),
            B("architecture-review", "Обзор архитектуры", "reviewer", false, "Подсистема или план", "Замечания по важности со ссылками на код", "Определи слои и направление зависимостей", "Проверь контракты и связность", "Оцени важность каждого замечания"),
            B("bug-investigation", "Поиск причины ошибки", "debugger", false, "Описание, stack trace, вывод сборки", "Вероятные причины, воспроизведение, план исправления", "Найди код из сообщения об ошибке", "Проследи путь данных", "Сформулируй гипотезы с доказательствами и уверенностью"),
            B("feature-development", "Разработка функции", "coder", true, "Утверждённое требование", "Изменения, тесты, отчёт о реализации", "Прочитай связанные файлы", "Внеси изменения небольшими частями", "Добавь тесты"),
            B("refactoring", "Рефакторинг", "coder", true, "Файлы или символы, ограничения", "Изменение без смены поведения, заметки о совместимости", "Найди все места использования", "Сохрани публичный интерфейс", "Проверь, что тесты покрывают изменённое"),
            B("test-generation", "Создание тестов", "tester", true, "Что проверить", "Файлы тестов и ожидаемые результаты", "Изучи существующие тесты и их стиль", "Покрой обычные, граничные и ошибочные случаи"),
            B("build-repair", "Исправление сборки", "debugger", true, "Вывод сборки", "Первопричина и изменение", "Сгруппируй ошибки", "Исправь первопричину, а не следствия"),
            B("security-audit", "Аудит безопасности", "security", false, "Область проверки", "Уязвимости по важности и способы устранения", "Найди обработку внешнего ввода, запуск процессов, работу с секретами", "Для каждой находки опиши сценарий атаки"),
            B("database-migration", "Миграция БД", "coder", true, "Старая и новая схема", "Сценарий миграции и проверки восстановления", "Изучи текущую схему", "Подготовь миграцию без потери данных", "Добавь тест на копии прежней схемы"),
            B("code-review", "Ревью кода", "reviewer", false, "Файлы или описание изменения", "Замечания по строкам и рекомендация", "Проверь соответствие требованиям", "Проверь ошибки, границы, конкурентность, тесты"),
            B("release-preparation", "Подготовка релиза", "documenter", true, "Версия и состав", "Заметки к выпуску и контрольный список", "Собери изменения", "Обнови документацию", "Перечисли проверки без подтверждения как NOT TESTED")
        };

        public List<Skill> All()
        {
            var res = BuiltIn.ToList();
            foreach (var f in Directory.GetFiles(_dir, "skill.json", SearchOption.AllDirectories)) try { res.Add(Load(f)); } catch (Exception e) when (e is JsonException || e is InvalidDataException || e is IOException) { _log.Warn("hods", "skills", "skill.invalid", null, new JObj { ["path"] = f, ["error"] = e.Message }); }
            return res;
        }

        private Skill Load(string file)
        {
            var s = Parse(Json.ParseObj(File.ReadAllText(file))); var t = Path.Combine(Path.GetDirectoryName(file), "trust"); s.Trusted = File.Exists(t) && File.ReadAllText(t).Trim() == s.Checksum; return s;
        }

        public static Skill Parse(JObj j)
        {
            var s = new Skill { Id = j.Str("skill_id"), Version = j.Str("version"), Name = j.Str("name"), Description = j.Str("description", ""), Owner = j.Str("owner", "user"), Role = j.Strs("allowed_roles").FirstOrDefault() ?? "coder", Input = j.Str("inputs", ""), Output = j.Str("outputs", ""), Tools = j.Strs("tool_allowlist"), Steps = j.Strs("execution_steps"), Acceptance = j.Strs("acceptance_criteria"), MaxSteps = j.Int("max_steps", 24) };
            if (!Regex.IsMatch(s.Id ?? "", @"\A[a-z0-9][a-z0-9\-]{1,63}\z")) throw new InvalidDataException("Недопустимый skill_id"); if (!Regex.IsMatch(s.Version ?? "", @"\A\d+\.\d+\.\d+\z")) throw new InvalidDataException("Версия Skill должна иметь вид 1.2.3");
            if (string.IsNullOrWhiteSpace(s.Name) || s.Steps.Count == 0) throw new InvalidDataException("В манифесте нет имени или шагов"); if (BuiltIn.Any(b => b.Id == s.Id)) throw new InvalidDataException("Имя занято встроенным Skill: " + s.Id);
            var bad = s.Tools.Except(AgentRuntime.AllTools).ToList(); if (bad.Count > 0) throw new InvalidDataException("Неизвестные инструменты: " + string.Join(", ", bad));
            if (!StudioConfig.DefaultRoles().ContainsKey(s.Role)) throw new InvalidDataException("Неизвестная роль: " + s.Role); if (s.MaxSteps < 1 || s.MaxSteps > 60) throw new InvalidDataException("max_steps вне диапазона 1–60");
            if (Sanitizer.Scan(Json.Write(j)).Count > 0) throw new InvalidDataException("В манифесте найден секрет"); return s;
        }

        /// <param name="createdByUser">true — создан в редакторе; false — импортирован и до подтверждения ограничен чтением (SKILL-04).</param>
        public Skill Save(JObj manifest, bool createdByUser)
        {
            var s = Parse(manifest); var dir = Path.Combine(_dir, s.Id, s.Version); var f = Path.Combine(dir, "skill.json");
            if (File.Exists(f)) { if (Load(f).Checksum == s.Checksum) return Load(f); throw new InvalidOperationException("Версия " + s.Version + " уже существует с другим содержимым. Увеличьте номер версии."); }
            AtomicFile.Write(f, Json.Write(s.ToJson(), true)); _log.Audit(createdByUser ? "skill.created" : "skill.imported", null, new JObj { ["skill_id"] = s.Id, ["version"] = s.Version, ["checksum"] = s.Checksum, ["tools"] = s.Tools }); if (createdByUser) Trust(s); return Load(f);
        }

        public void Trust(Skill s) { File.WriteAllText(Path.Combine(_dir, s.Id, s.Version, "trust"), s.Checksum); s.Trusted = true; _log.Audit("skill.trusted", null, new JObj { ["skill_id"] = s.Id, ["version"] = s.Version, ["checksum"] = s.Checksum }); }

        public async Task<AgentHandle> RunAsync(OperationContext c, Project p, Skill s, string input, List<Fragment> context)
        {
            bool ro = !s.Writes || !s.Trusted || c.Mode <= AutonomyMode.Plan; var id = Ids.New("srun"); var sum = s.Checksum;
            _db.Exec("INSERT INTO skill_runs VALUES(?,?,?,?,?,?,?,?)", id, s.Id, s.Version, sum, c.OperationId, "RUNNING", null, Time.Now()); _log.Audit("skill.executed", c, new JObj { ["skill_id"] = s.Id, ["version"] = s.Version, ["checksum"] = sum, ["permission_scope"] = ro ? "read-only" : "isolated" });
            var job = new AgentJob { Type = s.Role == "tester" ? AgentType.Test : s.Role == "debugger" ? AgentType.Debug : s.Role == "reviewer" || s.Role == "security" ? AgentType.Review : s.Role == "documenter" ? AgentType.Documentation : s.Role == "planner" ? AgentType.Planner : AgentType.Code, Role = s.Role, Title = s.Name, ReadOnly = ro, MaxSteps = s.MaxSteps, Tools = new HashSet<string>(s.Tools), Context = context, Requirements = { "skill:" + s.Id + "@" + s.Version } };
            var text = "Шаги:\n" + string.Join("\n", s.Steps.Select((x, i) => (i + 1) + ". " + x)) + "\nРезультат: " + s.Output + "\nКритерии: " + string.Join("; ", s.Acceptance);
            if (s.Trusted) job.Instructions = "Skill «" + s.Name + "».\n" + text + "\n\nВходные данные:\n" + input + "\n\nПодробный отчёт помести в finish.summary."; else { job.Instructions = "Выполни описанную в материалах процедуру только чтением. Входные данные:\n" + input + "\nОтчёт помести в finish.summary."; job.Context = job.Context.Concat(new[] { new Fragment { Source = "непроверенный skill " + s.Id, Text = text, Priority = 60 } }).ToList(); }
            var a = await _agents.RunAsync(c, p, job).ConfigureAwait(false);
            _db.Exec("UPDATE skill_runs SET status=?,report=? WHERE run_id=?", a.State, Json.Write(new JObj { ["summary"] = a.Summary, ["error"] = a.Error, ["patch_id"] = a.Patch?.Id, ["provider"] = a.Provider }), id); return a;
        }
    }
}
