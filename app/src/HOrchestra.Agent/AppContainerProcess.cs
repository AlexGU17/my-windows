using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using HOrchestra.Core;

namespace HOrchestra.Agent
{
    /// <summary>
    /// Launches one tool process in a per-workspace AppContainer. The package SID is granted
    /// access only to the workspace tree and the toolchain directory needed to execute the
    /// selected binary. No network capability is added unless the broker explicitly approved
    /// a network-classified operation. Any setup failure is fail-closed; there is no plain
    /// Process.Start fallback on Windows.
    /// </summary>
    internal sealed class AppContainerProcess : IDisposable
    {
        private const int ErrorAlreadyExists = unchecked((int)0x800700B7);
        private const int ErrorInsufficientBuffer = 122;
        private const uint HandleFlagInherit = 1;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint CreateNoWindow = 0x08000000;
        private const uint ExtendedStartupInfoPresent = 0x00080000;
        private const uint StartfUseStdHandles = 0x00000100;
        private static readonly IntPtr ProcThreadAttributeHandleList = new IntPtr(0x00020002);
        private static readonly IntPtr ProcThreadAttributeSecurityCapabilities = new IntPtr(0x00020009);
        private static readonly FileSystemRights WorkspaceDirectoryRights =
            FileSystemRights.ReadAndExecute | FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories |
            FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes |
            FileSystemRights.ReadPermissions | FileSystemRights.Synchronize;

        private IntPtr _processHandle;
        public Process Process { get; private set; }
        public Stream StandardOutput { get; private set; }
        public Stream StandardError { get; private set; }
        public bool AppContainerVerified { get; private set; }
        public bool NetworkCapabilityGranted { get; private set; }

        private AppContainerProcess(Process process, Stream stdout, Stream stderr, IntPtr processHandle, bool appContainerVerified, bool networkCapabilityGranted)
        {
            Process = process; StandardOutput = stdout; StandardError = stderr; _processHandle = processHandle;
            AppContainerVerified = appContainerVerified; NetworkCapabilityGranted = networkCapabilityGranted;
        }

        // The Process instance is obtained by PID because CreateProcessW created the process.
        // On .NET Framework, WaitForExit may close the transient handle for GetProcessById(),
        // after which ExitCode can throw NoProcessHandle. Keep and query the original Win32
        // process handle returned by CreateProcessW instead.
        public bool WaitForExit(int milliseconds)
        {
            if (_processHandle == IntPtr.Zero) throw new ObjectDisposedException(nameof(AppContainerProcess));
            var result = WaitForSingleObject(_processHandle, unchecked((uint)Math.Max(0, milliseconds)));
            if (result == 0) return true;          // WAIT_OBJECT_0
            if (result == 0x102) return false;     // WAIT_TIMEOUT
            if (result == 0xFFFFFFFF) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            throw new InvalidOperationException("Unexpected WaitForSingleObject result: 0x" + result.ToString("X8"));
        }

        public bool HasExited => WaitForExit(0);

        public int ExitCode
        {
            get
            {
                if (!HasExited) throw new InvalidOperationException("Нельзя получить ExitCode до завершения процесса.");
                uint code;
                if (!GetExitCodeProcess(_processHandle, out code))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось получить код завершения AppContainer-процесса.");
                return unchecked((int)code);
            }
        }

        public static AppContainerProcess Start(ProcessSpec spec, Action<string> onStage = null)
        {
            if (spec == null) throw new ArgumentNullException(nameof(spec));
            if (string.IsNullOrWhiteSpace(spec.SandboxRoot) || !Directory.Exists(spec.SandboxRoot))
                throw new InvalidOperationException("Для AppContainer не задан существующий корень workspace.");
            var workspace = Path.GetFullPath(spec.SandboxRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var cwd = Path.GetFullPath(spec.WorkingDirectory);
            if (!IsWithin(workspace, cwd))
                throw new InvalidOperationException("Рабочий каталог процесса находится вне workspace.");

            IntPtr appSid = IntPtr.Zero, appFolderPtr = IntPtr.Zero, attributeList = IntPtr.Zero;
            IntPtr securityCapabilitiesPtr = IntPtr.Zero, securityCapsPtr = IntPtr.Zero, handleListPtr = IntPtr.Zero, envPtr = IntPtr.Zero;
            string stage = "validate workspace and working directory";
            Action<string> reportStage = value =>
            {
                stage = value;
                try { onStage?.Invoke(value); } catch { /* diagnostics must not break the process launch */ }
            };
            reportStage(stage);
            IntPtr stdoutRead = IntPtr.Zero, stdoutWrite = IntPtr.Zero, stderrRead = IntPtr.Zero, stderrWrite = IntPtr.Zero;
            IntPtr stdinRead = IntPtr.Zero, stdinWrite = IntPtr.Zero;
            IntPtr capabilitySid = IntPtr.Zero;
            PROCESS_INFORMATION pi = new PROCESS_INFORMATION();
            bool processCreated = false;
            try
            {
                reportStage("create or derive AppContainer profile SID");
                var profileName = ProfileName(workspace);
                appSid = GetProfileSid(profileName);
                var sid = ToSecurityIdentifier(appSid);
                reportStage("resolve AppContainer profile folder");
                var hr = GetAppContainerFolderPath(sid.Value, out appFolderPtr);
                if (hr != 0) throw new InvalidOperationException("GetAppContainerFolderPath завершился с HRESULT 0x" + hr.ToString("X8") + ".");
                var appFolder = Marshal.PtrToStringUni(appFolderPtr);
                reportStage("prepare AppContainer profile folders");
                PrepareAppContainerFolders(appFolder);
                reportStage("grant minimal workspace traversal");
                EnsureTraversalAccess(workspace, sid, reportStage);
                reportStage("apply workspace ACL");
                GrantWorkspaceAccess(workspace, sid);

                reportStage("prepare isolated executable/toolchain");
                var originalExecutable = Path.GetFullPath(spec.Executable);
                if (IsPythonRuntime(originalExecutable))
                {
                    var isolatedPython = PreparePythonRuntimeCopy(originalExecutable, appFolder, sid);
                    spec.Executable = isolatedPython;
                    var pythonRoot = Path.GetDirectoryName(isolatedPython);
                    spec.Env["PYTHONHOME"] = pythonRoot;
                    var existingPath = spec.Env.TryGetValue("PATH", out var pathValue) ? pathValue : "";
                    spec.Env["PATH"] = pythonRoot + Path.PathSeparator + existingPath;
                }
                if (!IsWithin(appFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Path.GetFullPath(spec.Executable)))
                {
                    reportStage("apply executable/toolchain ACL");
                    GrantExecutableAccess(Path.GetFullPath(spec.Executable), sid, workspace);
                }

                if (spec.Network)
                {
                    if (!ConvertStringSidToSid("S-1-15-3-1", out capabilitySid))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось получить SID capability internetClient.");
                }

                reportStage("create redirected standard I/O pipes");
                var sa = new SECURITY_ATTRIBUTES { Length = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)), InheritHandle = true };
                if (!CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось создать stdout pipe.");
                if (!CreatePipe(out stderrRead, out stderrWrite, ref sa, 0))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось создать stderr pipe.");
                if (!CreatePipe(out stdinRead, out stdinWrite, ref sa, 0))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось создать stdin pipe.");
                if (!SetHandleInformation(stdoutRead, HandleFlagInherit, 0) ||
                    !SetHandleInformation(stderrRead, HandleFlagInherit, 0) ||
                    !SetHandleInformation(stdinWrite, HandleFlagInherit, 0))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось ограничить наследование pipe handles.");

                IntPtr attributeSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeSize);
                if (attributeSize == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось определить размер attribute list.");
                attributeList = Marshal.AllocHGlobal(attributeSize);
                if (!InitializeProcThreadAttributeList(attributeList, 2, 0, ref attributeSize))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось инициализировать process attribute list.");

                var caps = new SECURITY_CAPABILITIES
                {
                    AppContainerSid = appSid,
                    Capabilities = IntPtr.Zero,
                    CapabilityCount = 0,
                    Reserved = 0
                };
                if (spec.Network)
                {
                    securityCapsPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(SID_AND_ATTRIBUTES)));
                    Marshal.StructureToPtr(new SID_AND_ATTRIBUTES { Sid = capabilitySid, Attributes = 0x00000004 }, securityCapsPtr, false);
                    caps.Capabilities = securityCapsPtr;
                    caps.CapabilityCount = 1;
                }
                // UpdateProcThreadAttribute stores the lpValue pointer, not a private copy.
                // Keep this unmanaged SECURITY_CAPABILITIES value alive until after
                // DeleteProcThreadAttributeList in the outer finally block.
                reportStage("allocate SECURITY_CAPABILITIES attribute value");
                securityCapabilitiesPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(SECURITY_CAPABILITIES)));
                Marshal.StructureToPtr(caps, securityCapabilitiesPtr, false);
                reportStage("UpdateProcThreadAttribute(SECURITY_CAPABILITIES)");
                if (!UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeSecurityCapabilities,
                    securityCapabilitiesPtr, new UIntPtr((uint)Marshal.SizeOf(typeof(SECURITY_CAPABILITIES))), IntPtr.Zero, IntPtr.Zero))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось назначить AppContainer token.");

                reportStage("allocate and register inherited standard handles");
                handleListPtr = Marshal.AllocHGlobal(IntPtr.Size * 3);
                Marshal.WriteIntPtr(handleListPtr, 0, stdinRead);
                Marshal.WriteIntPtr(handleListPtr, IntPtr.Size, stdoutWrite);
                Marshal.WriteIntPtr(handleListPtr, IntPtr.Size * 2, stderrWrite);
                if (!UpdateProcThreadAttribute(attributeList, 0, ProcThreadAttributeHandleList,
                    handleListPtr, new UIntPtr((uint)(IntPtr.Size * 3)), IntPtr.Zero, IntPtr.Zero))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Не удалось ограничить список наследуемых handles.");

                reportStage("build AppContainer process startup information");
                var startup = new STARTUPINFOEX();
                startup.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
                startup.StartupInfo.dwFlags = StartfUseStdHandles;
                startup.StartupInfo.hStdInput = stdinRead;
                startup.StartupInfo.hStdOutput = stdoutWrite;
                startup.StartupInfo.hStdError = stderrWrite;
                startup.lpAttributeList = attributeList;

                reportStage("build isolated process environment");
                var environment = BuildEnvironment(spec.Env, appFolder);
                envPtr = Marshal.StringToHGlobalUni(environment);
                var commandLine = new StringBuilder(CommandLine.Join(new[] { spec.Executable }.Concat(spec.Args)));
                if (commandLine.Length > 32766) throw new InvalidOperationException("Командная строка превышает лимит Windows.");
                reportStage("CreateProcessW(AppContainer)");
                if (!CreateProcessW(spec.Executable, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                    ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateNoWindow,
                    envPtr, cwd, ref startup, out pi))
                {
                    var error = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException("Win32 " + error + ": " + new System.ComponentModel.Win32Exception(error).Message);
                }
                processCreated = true;

                reportStage("verify created process token (AppContainer SID and capabilities)");
                var tokenFacts = VerifyAppContainerToken(pi.hProcess, sid.Value, spec.Network);

                CloseIfValid(ref stdoutWrite); CloseIfValid(ref stderrWrite);
                CloseIfValid(ref stdinRead); CloseIfValid(ref stdinWrite);
                var process = Process.GetProcessById((int)pi.dwProcessId);
                CloseIfValid(ref pi.hThread);
                var stdout = new FileStream(new SafeFileHandle(stdoutRead, true), FileAccess.Read, 16384, false);
                stdoutRead = IntPtr.Zero;
                var stderr = new FileStream(new SafeFileHandle(stderrRead, true), FileAccess.Read, 16384, false);
                stderrRead = IntPtr.Zero;
                // Transfer the original CreateProcessW handle to the owner; do not close it
                // until stdout/stderr have drained and the exit code has been captured.
                var result = new AppContainerProcess(process, stdout, stderr, pi.hProcess, tokenFacts.AppContainerVerified, tokenFacts.NetworkCapabilityGranted);
                pi.hProcess = IntPtr.Zero;
                return result;
            }
            catch (Exception ex)
            {
                if (processCreated && pi.hProcess != IntPtr.Zero) { try { TerminateProcess(pi.hProcess, 1); } catch { } }
                throw new InvalidOperationException("AppContainer stage '" + stage + "' failed: " + ex.Message, ex);
            }
            finally
            {
                if (attributeList != IntPtr.Zero) { DeleteProcThreadAttributeList(attributeList); Marshal.FreeHGlobal(attributeList); }
                if (securityCapabilitiesPtr != IntPtr.Zero) Marshal.FreeHGlobal(securityCapabilitiesPtr);
                if (securityCapsPtr != IntPtr.Zero) Marshal.FreeHGlobal(securityCapsPtr);
                if (handleListPtr != IntPtr.Zero) Marshal.FreeHGlobal(handleListPtr);
                if (envPtr != IntPtr.Zero) Marshal.FreeHGlobal(envPtr);
                if (appFolderPtr != IntPtr.Zero) CoTaskMemFree(appFolderPtr);
                if (appSid != IntPtr.Zero) FreeSid(appSid);
                if (capabilitySid != IntPtr.Zero) LocalFree(capabilitySid);
                CloseIfValid(ref stdoutRead); CloseIfValid(ref stdoutWrite);
                CloseIfValid(ref stderrRead); CloseIfValid(ref stderrWrite);
                CloseIfValid(ref stdinRead); CloseIfValid(ref stdinWrite);
                CloseIfValid(ref pi.hThread); CloseIfValid(ref pi.hProcess);
            }
        }

        private static string BuildEnvironment(IDictionary<string, string> source, string appFolder)
        {
            var env = new Dictionary<string, string>(source ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
            var roaming = Path.Combine(appFolder, "Roaming");
            var profile = Path.Combine(appFolder, "Profile");
            var home = Path.Combine(appFolder, "Home");
            var temp = Path.Combine(appFolder, "Temp");
            var dotnet = Path.Combine(appFolder, "DotNet");
            var nuget = Path.Combine(appFolder, "NuGet");
            foreach (var p in new[] { roaming, profile, home, temp, dotnet, nuget }) Directory.CreateDirectory(p);
            env["LOCALAPPDATA"] = appFolder;
            env["APPDATA"] = roaming;
            env["USERPROFILE"] = profile;
            env["HOME"] = home;
            env["TEMP"] = temp;
            env["TMP"] = temp;
            env["DOTNET_CLI_HOME"] = dotnet;
            env["NUGET_PACKAGES"] = nuget;
            env.Remove("HOMEDRIVE"); env.Remove("HOMEPATH");
            var rows = env.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => x.Key + "=" + x.Value);
            return string.Join("\0", rows) + "\0";
        }

        private static void PrepareAppContainerFolders(string appFolder)
        {
            if (string.IsNullOrWhiteSpace(appFolder)) throw new InvalidOperationException("AppContainer profile path is empty.");
            Directory.CreateDirectory(appFolder);
            foreach (var p in new[] { "Roaming", "Profile", "Home", "Temp", "DotNet", "NuGet" })
                Directory.CreateDirectory(Path.Combine(appFolder, p));
        }

        private static string ProfileName(string workspace)
        {
            using (var sha = SHA256.Create())
            {
                var b = sha.ComputeHash(Encoding.UTF8.GetBytes(workspace.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant()));
                return "HOrchestra.CodeStudio." + BitConverter.ToString(b, 0, 16).Replace("-", "");
            }
        }

        private static bool IsWithin(string root, string path) =>
            path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static bool IsSensitiveFile(string relativePath)
        {
            var name = Path.GetFileName(relativePath);
            return Regex.IsMatch(name,
                @"\A(\.env(\..+)?|.*\.(pem|pfx|p12|key|ppk|kdbx|jks|keystore|snk)|id_(rsa|dsa|ecdsa|ed25519)|\.netrc|_netrc|\.npmrc|\.pypirc|\.git-credentials|credentials(\.json)?|secrets?\.(json|ya?ml|toml)|service-account.*\.json)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
                !name.EndsWith(".example", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".sample", StringComparison.OrdinalIgnoreCase);
        }

        private static IntPtr GetProfileSid(string name)
        {
            IntPtr sid;
            var hr = CreateAppContainerProfile(name, name, "H-Orchestra Code Studio isolated workspace process", IntPtr.Zero, 0, out sid);
            if (hr == 0) return sid;
            if (hr == ErrorAlreadyExists)
            {
                if (DeriveAppContainerSidFromAppContainerName(name, out sid) == 0) return sid;
                throw new InvalidOperationException("Не удалось получить SID существующего AppContainer profile.");
            }
            throw new InvalidOperationException("CreateAppContainerProfile завершился с HRESULT 0x" + hr.ToString("X8") + ".");
        }

        private static SecurityIdentifier ToSecurityIdentifier(IntPtr sid) => new SecurityIdentifier(SidToString(sid));

        private static string SidToString(IntPtr sid)
        {
            IntPtr text;
            if (!ConvertSidToStringSid(sid, out text))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "ConvertSidToStringSid failed.");
            try { return Marshal.PtrToStringUni(text); }
            finally { LocalFree(text); }
        }

        private sealed class TokenFacts
        {
            public bool AppContainerVerified;
            public bool NetworkCapabilityGranted;
        }

        private static TokenFacts VerifyAppContainerToken(IntPtr processHandle, string expectedAppContainerSid, bool expectedNetwork)
        {
            const uint TokenQuery = 0x0008;
            const int TokenIsAppContainer = 29;
            const int TokenCapabilities = 30;
            const int TokenAppContainerSid = 31;
            const string InternetClientSid = "S-1-15-3-1";
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(processHandle, TokenQuery, out token))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken failed.");

                var isAppContainer = ReadTokenUInt32(token, TokenIsAppContainer) != 0;
                if (!isAppContainer)
                    throw new InvalidOperationException("Созданный процесс не имеет TokenIsAppContainer.");

                IntPtr sidInfo = GetTokenInformationBuffer(token, TokenAppContainerSid);
                try
                {
                    var actualSid = Marshal.ReadIntPtr(sidInfo);
                    if (actualSid == IntPtr.Zero)
                        throw new InvalidOperationException("TokenAppContainerSid пуст.");
                    var actualSidText = SidToString(actualSid);
                    if (!string.Equals(actualSidText, expectedAppContainerSid, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("AppContainer SID токена не совпадает с SID профиля. Expected=" + expectedAppContainerSid + "; actual=" + actualSidText);
                }
                finally { Marshal.FreeHGlobal(sidInfo); }

                bool hasInternetClient = TokenHasCapability(token, TokenCapabilities, InternetClientSid);
                if (hasInternetClient != expectedNetwork)
                    throw new InvalidOperationException("internetClient capability mismatch. Expected=" + expectedNetwork + "; actual=" + hasInternetClient);

                return new TokenFacts { AppContainerVerified = true, NetworkCapabilityGranted = hasInternetClient };
            }
            finally { if (token != IntPtr.Zero) CloseHandle(token); }
        }

        private static uint ReadTokenUInt32(IntPtr token, int informationClass)
        {
            IntPtr buffer = GetTokenInformationBuffer(token, informationClass);
            try { return unchecked((uint)Marshal.ReadInt32(buffer)); }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static bool TokenHasCapability(IntPtr token, int informationClass, string capabilitySid)
        {
            IntPtr buffer = GetTokenInformationBuffer(token, informationClass);
            try
            {
                int count = Marshal.ReadInt32(buffer);
                if (count < 0 || count > 4096) throw new InvalidOperationException("Invalid TOKEN_GROUPS count: " + count);
                int offset = IntPtr.Size == 8 ? 8 : 4;
                int stride = Marshal.SizeOf(typeof(SID_AND_ATTRIBUTES));
                for (int i = 0; i < count; i++)
                {
                    IntPtr sid = Marshal.ReadIntPtr(buffer, offset + (i * stride));
                    if (sid != IntPtr.Zero && string.Equals(SidToString(sid), capabilitySid, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static IntPtr GetTokenInformationBuffer(IntPtr token, int informationClass)
        {
            uint needed = 0;
            GetTokenInformation(token, informationClass, IntPtr.Zero, 0, out needed);
            int error = Marshal.GetLastWin32Error();
            if (needed == 0)
                throw new System.ComponentModel.Win32Exception(error, "GetTokenInformation did not return a buffer size for information class " + informationClass + ".");
            IntPtr buffer = Marshal.AllocHGlobal(checked((int)needed));
            if (!GetTokenInformation(token, informationClass, buffer, needed, out needed))
            {
                error = Marshal.GetLastWin32Error();
                Marshal.FreeHGlobal(buffer);
                throw new System.ComponentModel.Win32Exception(error, "GetTokenInformation failed for information class " + informationClass + ".");
            }
            return buffer;
        }

        private static void GrantWorkspaceAccess(string root, SecurityIdentifier sid)
        {
            var stack = new Stack<string>(); stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                AddDirectoryRule(dir, sid, WorkspaceDirectoryRights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
                foreach (var entry in Directory.GetFileSystemEntries(dir))
                {
                    var attr = File.GetAttributes(entry);
                    if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attr & FileAttributes.Directory) != 0) { stack.Push(entry); continue; }
                    var rel = entry.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/');
                    bool sensitive = IsSensitiveFile(rel);
                    if (rel.Equals(".git/config", StringComparison.OrdinalIgnoreCase))
                    {
                        try { sensitive = Sanitizer.Scan(File.ReadAllText(entry)).Count > 0; }
                        catch (IOException) { sensitive = true; }
                        catch (UnauthorizedAccessException) { sensitive = true; }
                    }
                    if (sensitive) ProtectSensitiveFile(entry);
                    else AddFileRule(entry, sid, FileSystemRights.Modify, AccessControlType.Allow);
                }
            }
        }

        private static bool IsPythonRuntime(string executable)
        {
            var root = Path.GetDirectoryName(executable);
            return Path.GetFileName(executable).Equals("python.exe", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(Path.Combine(root, "Lib")) &&
                Directory.Exists(Path.Combine(root, "DLLs"));
        }

        private static string PreparePythonRuntimeCopy(string executable, string appFolder, SecurityIdentifier sid)
        {
            var sourceRoot = Path.GetDirectoryName(Path.GetFullPath(executable));
            var fingerprint = FingerprintPythonRuntime(sourceRoot, executable);
            var cacheParent = Path.Combine(appFolder, "ToolchainCache");
            Directory.CreateDirectory(cacheParent);

            // The package SID receives read/execute only on ToolchainCache. The ordinary
            // interactive user retains inherited modify rights so the broker can provision
            // and refresh the cached runtime. An ACL marker prevents repeated DACL rewrites.
            var aclMarker = Path.Combine(cacheParent, ".hcs-acl-ready");
            if (!File.Exists(aclMarker))
            {
                ProtectToolchainDirectory(cacheParent, sid);
                File.WriteAllText(aclMarker, "AppContainer Python cache ACL v1", new UTF8Encoding(false));
            }

            var targetRoot = Path.Combine(cacheParent, "python-" + fingerprint.Substring(0, 20));
            var targetExecutable = Path.Combine(targetRoot, "python.exe");
            var completeMarker = Path.Combine(targetRoot, ".copy-complete");
            if (File.Exists(targetExecutable) && File.Exists(completeMarker))
                return targetExecutable;

            // A previous interrupted copy is discarded by the broker. The container has
            // no write permission to this tree, so it cannot replace the marker or runtime.
            if (Directory.Exists(targetRoot)) Directory.Delete(targetRoot, true);
            Directory.CreateDirectory(targetRoot);

            foreach (var file in Directory.GetFiles(sourceRoot))
            {
                var name = Path.GetFileName(file);
                var extension = Path.GetExtension(file);
                bool required =
                    name.Equals("python.exe", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("pythonw.exe", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("python3.exe", StringComparison.OrdinalIgnoreCase) ||
                    (name.StartsWith("python", StringComparison.OrdinalIgnoreCase) &&
                        (extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                         extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith("._pth", StringComparison.OrdinalIgnoreCase))) ||
                    name.StartsWith("vcruntime", StringComparison.OrdinalIgnoreCase) &&
                        extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase);
                if (required) File.Copy(file, Path.Combine(targetRoot, name), true);
            }

            CopyPythonDirectory(Path.Combine(sourceRoot, "DLLs"), Path.Combine(targetRoot, "DLLs"));
            CopyPythonDirectory(Path.Combine(sourceRoot, "Lib"), Path.Combine(targetRoot, "Lib"));
            var tcl = Path.Combine(sourceRoot, "tcl");
            if (Directory.Exists(tcl)) CopyPythonDirectory(tcl, Path.Combine(targetRoot, "tcl"));

            if (!File.Exists(targetExecutable) || !File.Exists(Path.Combine(targetRoot, "python312.dll")))
                throw new InvalidOperationException("Isolated Python runtime copy is incomplete: python.exe/python312.dll is missing.");

            File.WriteAllText(completeMarker, fingerprint, new UTF8Encoding(false));
            return targetExecutable;
        }

        private static void ProtectToolchainDirectory(string path, SecurityIdentifier sid)
        {
            var security = Directory.GetAccessControl(path, AccessControlSections.Access);
            security.SetAccessRuleProtection(true, true);
            var inheritedAppRules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .Where(rule =>
                {
                    var value = rule.IdentityReference.Value;
                    return value.StartsWith("S-1-15-2-", StringComparison.OrdinalIgnoreCase) ||
                           value.StartsWith("S-1-15-3-", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
            foreach (var rule in inheritedAppRules) security.RemoveAccessRuleSpecific(rule);
            security.SetAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            Directory.SetAccessControl(path, security);
        }

        private static string FingerprintPythonRuntime(string root, string executable)
        {
            var rows = new List<string>();
            foreach (var file in Directory.GetFiles(root))
            {
                var name = Path.GetFileName(file);
                var ext = Path.GetExtension(file);
                if (name.Equals("python.exe", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("pythonw.exe", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("python3.exe", StringComparison.OrdinalIgnoreCase) ||
                    (name.StartsWith("python", StringComparison.OrdinalIgnoreCase) &&
                        (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
                         name.EndsWith("._pth", StringComparison.OrdinalIgnoreCase))) ||
                    name.StartsWith("vcruntime", StringComparison.OrdinalIgnoreCase) &&
                        ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                    rows.Add(FileFingerprint(file));
            }
            foreach (var directory in new[] { Path.Combine(root, "DLLs"), Path.Combine(root, "Lib"), Path.Combine(root, "tcl") })
                if (Directory.Exists(directory))
                    AppendPythonTreeFingerprint(directory, root, rows);

            rows.Sort(StringComparer.OrdinalIgnoreCase);
            rows.Add("version=" + FileVersionInfo.GetVersionInfo(executable).FileVersion);
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", rows)));
                return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string FileFingerprint(string path)
        {
            var info = new FileInfo(path);
            return path + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
        }

        private static void AppendPythonTreeFingerprint(string directory, string root, List<string> rows)
        {
            foreach (var file in Directory.GetFiles(directory))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                rows.Add(FileFingerprint(file));
            }
            foreach (var child in Directory.GetDirectories(directory))
            {
                var name = Path.GetFileName(child);
                if (name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                AppendPythonTreeFingerprint(child, root, rows);
            }
        }

        private static void CopyPythonDirectory(string source, string destination)
        {
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException("Python runtime directory is missing: " + source);
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
            }
            foreach (var child in Directory.GetDirectories(source))
            {
                var name = Path.GetFileName(child);
                if (name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                CopyPythonDirectory(child, Path.Combine(destination, name));
            }
        }

        private static void GrantExecutableAccess(string executable, SecurityIdentifier sid, string workspace)
        {
            if (!File.Exists(executable)) throw new FileNotFoundException("Tool executable does not exist.", executable);
            if (IsWithin(workspace, executable)) return;

            // Windows and Program Files are protected OS/application roots. Their existing
            // ACLs already permit AppContainer package execution; never rewrite them.
            var knownRoots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(Path.GetFullPath)
                .ToArray();
            if (knownRoots.Any(root => IsWithin(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), executable)))
                return;

            var dir = Path.GetDirectoryName(executable);
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrWhiteSpace(parent)) EnsureTraversalAccess(parent, sid);
            var toolchainRights = FileSystemRights.ReadAndExecute | FileSystemRights.Traverse |
                FileSystemRights.ReadAttributes | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize;
            AddDirectoryRule(dir, sid, toolchainRights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        }

        // Grant only traversal on path components outside the workspace; never grant directory listing or writes.
        private static void EnsureTraversalAccess(string path, SecurityIdentifier sid, Action<string> onStage = null)
        {
            Action<string> report = value =>
            {
                try { onStage?.Invoke(value); } catch { /* telemetry must not affect ACL setup */ }
            };

            report("workspace traversal: canonicalize path");
            var full = Path.GetFullPath(path);
            var volume = Path.GetPathRoot(full);
            report("workspace traversal: validate volume root");
            if (string.IsNullOrWhiteSpace(volume) || !Directory.Exists(volume))
                throw new DirectoryNotFoundException("Корень тома для AppContainer недоступен.");

            // D:\ on hosted Windows runners is the root of the ephemeral workspace volume.
            // Writing its DACL may trigger volume-wide ACL processing and block for minutes.
            // Do not mutate the volume root. Read its current DACL and record whether the
            // per-package AppContainer SID already has traversal rights; then only update
            // the concrete parent directories below the root. If the volume root does not
            // permit traversal, the subsequent working-directory probe must fail closed.
            report("workspace traversal: inspect volume-root DACL (read-only)");
            var rootSecurity = Directory.GetAccessControl(volume, AccessControlSections.Access);
            var allRootRules = rootSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .ToList();
            bool AllowsTraversal(string identitySid) => allRootRules.Any(rule =>
                rule.IdentityReference.Value.Equals(identitySid, StringComparison.OrdinalIgnoreCase) &&
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & (FileSystemRights.Traverse | FileSystemRights.ReadAndExecute)) != 0);
            bool packageAllowsTraversal = AllowsTraversal(sid.Value);
            bool allPackagesAllowsTraversal = AllowsTraversal("S-1-15-2-1");
            bool restrictedPackagesAllowsTraversal = AllowsTraversal("S-1-15-2-2");
            report("workspace traversal: volume-root DACL inspected; package=" + packageAllowsTraversal +
                "; all-application-packages=" + allPackagesAllowsTraversal +
                "; all-restricted-application-packages=" + restrictedPackagesAllowsTraversal);

            var current = volume;
            var relative = full.Substring(volume.Length);
            int component = 0;
            foreach (var part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                component++;
                current = Path.Combine(current, part);
                report("workspace traversal: validate parent component " + component);
                if (!Directory.Exists(current))
                    throw new DirectoryNotFoundException("Не найден компонент пути workspace №" + component + ".");
                var rights = FileSystemRights.Traverse | FileSystemRights.ReadAttributes |
                    FileSystemRights.ReadPermissions | FileSystemRights.Synchronize;
                report("workspace traversal: read parent DACL " + component);
                var security = Directory.GetAccessControl(current, AccessControlSections.Access);
                security.SetAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.None,
                    PropagationFlags.None, AccessControlType.Allow));
                report("workspace traversal: write parent DACL " + component);
                Directory.SetAccessControl(current, security);
                report("workspace traversal: parent DACL complete " + component);
            }
            report("workspace traversal: complete");
        }

        private static void AddDirectoryRule(string path, SecurityIdentifier sid, FileSystemRights rights, InheritanceFlags inheritance)
        {
            var security = Directory.GetAccessControl(path, AccessControlSections.Access);
            security.SetAccessRule(new FileSystemAccessRule(sid, rights, inheritance, PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(path, security);
        }

        private static void AddFileRule(string path, SecurityIdentifier sid, FileSystemRights rights, AccessControlType type)
        {
            var security = File.GetAccessControl(path, AccessControlSections.Access);
            security.SetAccessRule(new FileSystemAccessRule(sid, rights, type));
            File.SetAccessControl(path, security);
        }

        private static void ProtectSensitiveFile(string path)
        {
            // Lowbox/AppContainer access checks use package/capability SIDs in the
            // allow-ACE pass; a package-SID DENY ACE is not a reliable way to revoke
            // an inherited package allow. Protect inheritance while preserving the
            // normal user's existing permissions, then remove all package/capability
            // allow entries from this sensitive file. The broker (running as the
            // interactive user) retains its original access; AppContainer children
            // have no package/capability grant with which to open the file.
            var security = File.GetAccessControl(path, AccessControlSections.Access);
            security.SetAccessRuleProtection(true, true);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .Where(rule =>
                {
                    var value = rule.IdentityReference.Value;
                    return value.StartsWith("S-1-15-2-", StringComparison.OrdinalIgnoreCase) ||
                           value.StartsWith("S-1-15-3-", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
            foreach (var rule in rules) security.RemoveAccessRuleSpecific(rule);
            File.SetAccessControl(path, security);
        }

        public void Dispose()
        {
            try { StandardOutput?.Dispose(); } catch { }
            try { StandardError?.Dispose(); } catch { }
            try { Process?.Dispose(); } catch { }
            CloseIfValid(ref _processHandle);
        }

        private static void CloseIfValid(ref IntPtr handle)
        {
            if (handle != IntPtr.Zero && handle != new IntPtr(-1)) { CloseHandle(handle); handle = IntPtr.Zero; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES { public int Length; public IntPtr SecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle; }
        [StructLayout(LayoutKind.Sequential)]
        private struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_CAPABILITIES { public IntPtr AppContainerSid; public IntPtr Capabilities; public uint CapabilityCount; public uint Reserved; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
            public uint dwFlags; public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }

        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        private static extern int CreateAppContainerProfile(string name, string displayName, string description, IntPtr capabilities, uint capabilityCount, out IntPtr appContainerSid);
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr appContainerSid);
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        private static extern int GetAppContainerFolderPath(string appContainerSid, out IntPtr path);
        [DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr pv);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr stringSid);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ConvertStringSidToSid(string stringSid, out IntPtr sid);
        [DllImport("advapi32.dll")]
        private static extern IntPtr FreeSid(IntPtr sid);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out IntPtr readPipe, out IntPtr writePipe, ref SECURITY_ATTRIBUTES attributes, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr attributeList, int attributeCount, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr attributeList, uint flags, IntPtr attribute, IntPtr value, UIntPtr size, IntPtr previousValue, IntPtr returnSize);
        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFOEX startupInfo, out PROCESS_INFORMATION processInformation);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information, uint informationLength, out uint returnLength);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
