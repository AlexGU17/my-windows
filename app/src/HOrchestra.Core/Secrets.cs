using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace HOrchestra.Core
{
    public interface ISecretStore
    {
        bool Has(string name);
        string Get(string name);
        void Set(string name, string value);
        void Delete(string name);
    }

    public sealed class SecretUnavailableException : Exception
    {
        public SecretUnavailableException(string m, Exception inner = null) : base(m, inner) { }
    }

    /// <summary>Секреты зашифрованы DPAPI в области текущего пользователя Windows. В SQLite, настройки и журнал они не попадают (SEC-01).</summary>
    public sealed class DpapiSecretStore : ISecretStore
    {
        private readonly string _dir;
        private readonly LogManager _log;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("H-Orchestra Code Studio v1");

        public DpapiSecretStore(string dir, LogManager log = null) { _dir = dir; _log = log; Directory.CreateDirectory(dir); }

        private string PathOf(string name)
        {
            if (!Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9\-]{0,63}\z")) throw new ArgumentException("Недопустимое имя секрета");
            return Path.Combine(_dir, name + ".bin");
        }

        public bool Has(string name) => File.Exists(PathOf(name));

        public string Get(string name)
        {
            var p = PathOf(name);
            if (!File.Exists(p)) throw new SecretUnavailableException("Ключ «" + name + "» не задан");
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(p), Entropy, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException e)
            {
                throw new SecretUnavailableException("Ключ «" + name + "» нельзя расшифровать: сменился пользователь или профиль Windows. Введите ключ заново.", e);
            }
        }

        public void Set(string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Пустой ключ");
            bool replaced = Has(name);
            AtomicFile.Write(PathOf(name), ProtectedData.Protect(Encoding.UTF8.GetBytes(value.Trim()), Entropy, DataProtectionScope.CurrentUser));
            _log?.Audit(replaced ? "secret.rotated" : "secret.created", null, new JObj { ["secret_name"] = name });
        }

        public void Delete(string name)
        {
            var p = PathOf(name);
            if (!File.Exists(p)) return;
            File.Delete(p);
            _log?.Audit("secret.deleted", null, new JObj { ["secret_name"] = name });
        }
    }
}
