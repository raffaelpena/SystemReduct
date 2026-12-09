using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using SystemReduct.Native;
using SystemReduct.Services;

namespace SystemReduct.Tests
{
    public static class DiskCleanupSecurityTests
    {
        private const string Suite = "DiskCleanupSecurityTests";

        public static void Register(TestRegistry reg)
        {
            reg.AddRegression(Suite, "CleanTemp_NormalDirectory_DeletesFilesAndPreservesRoot", CleanTemp_NormalDirectory_DeletesFilesAndPreservesRoot);
            reg.AddRegression(Suite, "CleanTemp_Subdirectory_DeletesNestedFilesAndEmptySubdir", CleanTemp_Subdirectory_DeletesNestedFilesAndEmptySubdir);
            reg.AddRegression(Suite, "CleanTemp_JunctionPointingOutside_IsBlockedAndTargetPreserved", CleanTemp_JunctionPointingOutside_IsBlockedAndTargetPreserved);
            reg.AddRegression(Suite, "CleanTemp_CyclicJunction_DoesNotRecurseOrOverflow", CleanTemp_CyclicJunction_DoesNotRecurseOrOverflow);
            reg.AddRegression(Suite, "CleanTemp_SymbolicLink_IsBlockedAndTargetPreserved_Conditional", CleanTemp_SymbolicLink_IsBlockedAndTargetPreserved_Conditional);
            reg.AddRegression(Suite, "CleanTemp_InaccessibleDirectory_IsSkippedSafely", CleanTemp_InaccessibleDirectory_IsSkippedSafely);
            reg.AddRegression(Suite, "CleanTemp_LockedFileByAnotherHandle_IsSkippedInUse", CleanTemp_LockedFileByAnotherHandle_IsSkippedInUse);
            reg.AddRegression(Suite, "CleanTemp_InvalidAndUncPaths_AreBlockedSafely", CleanTemp_InvalidAndUncPaths_AreBlockedSafely);
            reg.AddRegression(Suite, "CleanTemp_CriticalSystemRoots_AreExplicitlyBlocked", CleanTemp_CriticalSystemRoots_AreExplicitlyBlocked);
            reg.AddRegression(Suite, "CleanTemp_LongRelativeTree_HandledWithoutCrash", CleanTemp_LongRelativeTree_HandledWithoutCrash);
            reg.AddRegression(Suite, "GetAuthorizedTempFolders_IncludesWindowsTempOnlyWhenAdmin", GetAuthorizedTempFolders_IncludesWindowsTempOnlyWhenAdmin);
            reg.AddRegression(Suite, "IsSafeResolvedEntry_BlocksReparsePointUncDifferentVolumeAndPrefixEscape", IsSafeResolvedEntry_BlocksReparsePointUncDifferentVolumeAndPrefixEscape);
            reg.AddRegression(Suite, "NativeFileStructures_MatchWin32BinaryLayout", NativeFileStructures_MatchWin32BinaryLayout);
            reg.AddRegression(Suite, "DeleteEmptyDir_UnsafeDirectory_BlocksDeletionAndIncrementsSkippedUnsafe", DeleteEmptyDir_UnsafeDirectory_BlocksDeletionAndIncrementsSkippedUnsafe);
            reg.AddRegression(Suite, "DeleteEmptyDir_UnsafeDirectory_LogsRejectionInApiLogger", DeleteEmptyDir_UnsafeDirectory_LogsRejectionInApiLogger);
        }

        private static string CreateWorkDir(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(), "SystemReduct_SecTest_" + tag + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void SafeCleanupDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try
            {
                // Remove junctions/symlinks sem seguir o destino antes de deletar recursivamente
                RemoveReparseSubdirsOnly(dir);
                Directory.Delete(dir, true);
            }
            catch
            {
            }
        }

        private static void RemoveReparseSubdirsOnly(string dir)
        {
            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch { return; }

            foreach (string sub in subs)
            {
                try
                {
                    FileAttributes attrs = File.GetAttributes(sub);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        Directory.Delete(sub, false);
                    }
                    else
                    {
                        RemoveReparseSubdirsOnly(sub);
                    }
                }
                catch
                {
                }
            }
        }

        private static ProcessExecutionResult RunCmd(string cmdLine)
        {
            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            return StartupService.RunProcessWithTimeout(cmdExe, "/c " + cmdLine, 5000);
        }

        private static void CleanTemp_NormalDirectory_DeletesFilesAndPreservesRoot()
        {
            string root = CreateWorkDir("normal");
            try
            {
                string f1 = Path.Combine(root, "a.tmp");
                string f2 = Path.Combine(root, "b.log");
                File.WriteAllText(f1, "conteudo de teste 1");
                File.WriteAllText(f2, "conteudo de teste 2");

                DiskNetworkReducer reducer = new DiskNetworkReducer();
                TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(root);

                Assert.Equal(2, res.FilesDeleted, "Dois arquivos normais deveriam ser removidos.");
                Assert.False(File.Exists(f1), "a.tmp deveria ter sido deletado.");
                Assert.False(File.Exists(f2), "b.log deveria ter sido deletado.");
                Assert.True(Directory.Exists(root), "A raiz autorizada nunca deve ser removida.");
                Assert.Equal(0, res.SkippedUnsafe, "Nenhum caminho seguro deveria ser bloqueado.");
            }
            finally
            {
                SafeCleanupDir(root);
            }
        }

        private static void CleanTemp_Subdirectory_DeletesNestedFilesAndEmptySubdir()
        {
            string root = CreateWorkDir("subdir");
            try
            {
                string sub = Path.Combine(root, "nivel1");
                string deep = Path.Combine(sub, "nivel2");
                Directory.CreateDirectory(deep);
                string nestedFile = Path.Combine(deep, "nested.tmp");
                File.WriteAllText(nestedFile, "arquivo aninhado");

                DiskNetworkReducer reducer = new DiskNetworkReducer();
                TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(root);

                Assert.Equal(1, res.FilesDeleted, "Arquivo aninhado deveria ser removido.");
                Assert.Equal(2, res.DirectoriesDeleted, "Os dois subdiretorios vazios deveriam ser removidos.");
                Assert.False(Directory.Exists(sub), "Subdiretorio vazio deveria ter sido removido.");
                Assert.True(Directory.Exists(root), "A raiz autorizada deve permanecer intacta.");
            }
            finally
            {
                SafeCleanupDir(root);
            }
        }

        private static void CleanTemp_JunctionPointingOutside_IsBlockedAndTargetPreserved()
        {
            string root = CreateWorkDir("junc_root");
            string outside = CreateWorkDir("junc_outside");
            try
            {
                string victimFile = Path.Combine(outside, "nao_apagar.txt");
                File.WriteAllText(victimFile, "arquivo fora da pasta temporaria");

                string safeFile = Path.Combine(root, "ok_apagar.tmp");
                File.WriteAllText(safeFile, "arquivo interno seguro");

                string junctionPath = Path.Combine(root, "escape_junction");
                ProcessExecutionResult mk = RunCmd(string.Format("mklink /J \"{0}\" \"{1}\"", junctionPath, outside));
                if (mk.ExitCode != 0 || !Directory.Exists(junctionPath))
                {
                    throw new TestSkippedException("Nao foi possivel criar junction via mklink /J: " + mk.CombinedOutput);
                }

                DiskNetworkReducer reducer = new DiskNetworkReducer();
                TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(root);

                Assert.False(File.Exists(safeFile), "Arquivo legitimo dentro da raiz deveria ser apagado.");
                Assert.True(File.Exists(victimFile), "CRITICO: arquivo fora da raiz (alvo da junction) DEVE permanecer intacto!");
                Assert.True(Directory.Exists(outside), "Diretorio externo DEVE permanecer intacto!");
                Assert.True(res.SkippedUnsafe >= 1, "Junction deveria ser contabilizada em SkippedUnsafe.");
            }
            finally
            {
                SafeCleanupDir(root);
                SafeCleanupDir(outside);
            }
        }

        private static void CleanTemp_CyclicJunction_DoesNotRecurseOrOverflow()
        {
            string root = CreateWorkDir("junc_cycle");
            try
            {
                string sub = Path.Combine(root, "sub");
                Directory.CreateDirectory(sub);
                string loopLink = Path.Combine(sub, "loop_to_root");
                ProcessExecutionResult mk = RunCmd(string.Format("mklink /J \"{0}\" \"{1}\"", loopLink, root));
                if (mk.ExitCode != 0 || !Directory.Exists(loopLink))
                {
                    throw new TestSkippedException("Nao foi possivel criar junction ciclica: " + mk.CombinedOutput);
                }

                DiskNetworkReducer reducer = new DiskNetworkReducer();
                TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(root);

                Assert.True(res.SkippedUnsafe >= 1, "Junction ciclica deve ser bloqueada sem StackOverflow.");
                Assert.True(Directory.Exists(root), "Raiz deve permanecer intacta.");
            }
            finally
            {
                SafeCleanupDir(root);
            }
        }

        private static void CleanTemp_SymbolicLink_IsBlockedAndTargetPreserved_Conditional()
        {
            string root = CreateWorkDir("sym_root");
            string outside = CreateWorkDir("sym_outside");
            try
            {
                string victimFile = Path.Combine(outside, "symlink_target.txt");
                File.WriteAllText(victimFile, "alvo de symlink fora da raiz");

                string dirSymLink = Path.Combine(root, "dir_symlink");
                string fileSymLink = Path.Combine(root, "file_symlink.txt");

                ProcessExecutionResult mkDir = RunCmd(string.Format("mklink /D \"{0}\" \"{1}\"", dirSymLink, outside));
                if (mkDir.ExitCode != 0)
                {
                    throw new TestSkippedException(
                        "Teste condicional de symlink ignorado: criacao de symlink requer Admin ou Modo Desenvolvedor (" + mkDir.CombinedOutput + ")");
                }

                RunCmd(string.Format("mklink \"{0}\" \"{1}\"", fileSymLink, victimFile));

                DiskNetworkReducer reducer = new DiskNetworkReducer();
                TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(root);

                Assert.True(File.Exists(victimFile), "CRITICO: arquivo alvo do symlink DEVE permanecer intacto!");
                Assert.True(Directory.Exists(outside), "Diretorio alvo do symlink DEVE permanecer intacto!");
                Assert.True(res.SkippedUnsafe >= 1, "Symlinks devem ser bloqueados e contabilizados em SkippedUnsafe.");
            }
            finally
            {
                SafeCleanupDir(root);
                SafeCleanupDir(outside);
            }
        }

        private static void CleanTemp_InaccessibleDirectory_IsSkippedSafely()
        {
            string root = CreateWorkDir("acl");
            string lockedDir = Path.Combine(root, "sem_acesso");
            Directory.CreateDirectory(lockedDir);
            string innerFile = Path.Combine(lockedDir, "secret.tmp");
            File.WriteAllText(innerFile, "protegido por ACL");

            WindowsIdentity me = WindowsIdentity.GetCurrent();
            FileSystemAccessRule denyRule = new FileSystemAccessRule(
                me.User,
                FileSystemRights.ListDirectory | FileSystemRights.ReadData | FileSystemRights.ReadAttributes,
                AccessControlType.Deny);

            bool aclApplied = false;
            try
            {
                DirectorySecurity sec = Directory.GetAccessControl(lockedDir);
                sec.AddAccessRule(denyRule);
                Directory.SetAccessControl(lockedDir, sec);
                aclApplied = true;

                // Confirma se o ambiente realmente impoe a ACL Deny antes de testar o comportamento
                bool deniedByOs = false;
                try
                {
                    Directory.GetFiles(lockedDir);
                }
                catch (UnauthorizedAccessException)
                {
                    deniedByOs = true;
                }

                if (!deniedByOs)
                {
                    throw new TestSkippedException("Ambiente atual (sandbox/ACL virtualizada) nao bloqueou leitura apos SetAccessControl(Deny).");
                }

                string okFile = Path.Combine(root, "normal.tmp");
                File.WriteAllText(okFile, "deve ser limpo mesmo com outra pasta bloqueada");

                DiskNetworkReducer reducer = new DiskNetworkReducer();
                TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(root);

                Assert.False(File.Exists(okFile), "Arquivo normal fora da pasta bloqueada deve ser removido.");
                Assert.True(res.SkippedAccessDenied >= 1, "Pasta sem permissao deve ser contabilizada em SkippedAccessDenied.");
            }
            finally
            {
                if (aclApplied)
                {
                    try
                    {
                        DirectorySecurity sec = Directory.GetAccessControl(lockedDir);
                        sec.RemoveAccessRule(denyRule);
                        Directory.SetAccessControl(lockedDir, sec);
                    }
                    catch
                    {
                    }
                }
                SafeCleanupDir(root);
            }
        }

        private static void CleanTemp_LockedFileByAnotherHandle_IsSkippedInUse()
        {
            string root = CreateWorkDir("locked");
            try
            {
                string lockedFile = Path.Combine(root, "em_uso.tmp");
                string freeFile = Path.Combine(root, "livre.tmp");
                File.WriteAllText(freeFile, "pode apagar");

                using (FileStream fs = new FileStream(lockedFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    byte[] data = new byte[] { 1, 2, 3, 4 };
                    fs.Write(data, 0, data.Length);
                    fs.Flush();

                    DiskNetworkReducer reducer = new DiskNetworkReducer();
                    TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(root);

                    Assert.Equal(1, res.FilesDeleted, "Apenas o arquivo livre deve ser deletado.");
                    Assert.True(res.SkippedInUse >= 1, "Arquivo bloqueado deve ser contabilizado em SkippedInUse.");
                    Assert.True(File.Exists(lockedFile), "Arquivo bloqueado deve continuar existindo.");
                    Assert.False(File.Exists(freeFile), "Arquivo livre deve ter sido apagado.");
                }
            }
            finally
            {
                SafeCleanupDir(root);
            }
        }

        private static void CleanTemp_InvalidAndUncPaths_AreBlockedSafely()
        {
            DiskNetworkReducer reducer = new DiskNetworkReducer();

            TempCleanupResult r1 = reducer.CleanDirectoryWithinAuthorizedRoot(null);
            Assert.True(r1.SkippedUnsafe >= 1, "Caminho null deve ser bloqueado.");

            TempCleanupResult r2 = reducer.CleanDirectoryWithinAuthorizedRoot("C:\\invalido|<>?*path");
            Assert.True(r2.SkippedUnsafe >= 1, "Caminho com caracteres invalidos deve ser bloqueado sem crash.");

            TempCleanupResult r3 = reducer.CleanDirectoryWithinAuthorizedRoot(@"\\127.0.0.1\C$\Windows\Temp");
            Assert.True(r3.SkippedUnsafe >= 1, "Caminho UNC/rede deve ser bloqueado.");
            Assert.Equal(0, r3.FilesDeleted, "Nenhum arquivo de caminho UNC deve ser deletado.");
        }

        private static void GetAuthorizedTempFolders_IncludesWindowsTempOnlyWhenAdmin()
        {
            string winTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");

            List<string> userFolders = DiskNetworkReducer.GetAuthorizedTempFolders(false);
            Assert.True(userFolders.Count >= 1, "Deve incluir %TEMP% do usuario.");
            foreach (string f in userFolders)
            {
                Assert.False(
                    string.Equals(f, winTemp, StringComparison.OrdinalIgnoreCase),
                    "Modo usuario NAO deve incluir C:\\Windows\\Temp.");
            }

            List<string> adminFolders = DiskNetworkReducer.GetAuthorizedTempFolders(true);
            bool hasWinTemp = false;
            foreach (string f in adminFolders)
            {
                if (string.Equals(f, winTemp, StringComparison.OrdinalIgnoreCase))
                {
                    hasWinTemp = true;
                    break;
                }
            }
            if (Directory.Exists(winTemp))
            {
                Assert.True(hasWinTemp, "Modo Admin deve incluir C:\\Windows\\Temp quando existir.");
            }
        }

        private static void IsSafeResolvedEntry_BlocksReparsePointUncDifferentVolumeAndPrefixEscape()
        {
            string root = @"\\?\C:\Users\User\AppData\Local\Temp";
            string prefix = root + @"\";
            uint vol = 0x1234ABCD;
            uint normalFile = 0x20; // ARCHIVE
            uint normalDir = Kernel32Api.FILE_ATTRIBUTE_DIRECTORY;
            uint reparseDir = Kernel32Api.FILE_ATTRIBUTE_DIRECTORY | Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT;
            uint reparseFile = Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT;

            Assert.True(
                DiskNetworkReducer.IsSafeResolvedEntry(prefix + "ok.tmp", root, prefix, vol, vol, normalFile, false, false),
                "Arquivo valido dentro da raiz deve ser permitido.");

            Assert.True(
                DiskNetworkReducer.IsSafeResolvedEntry(prefix + "sub", root, prefix, vol, vol, normalDir, true, false),
                "Subdiretorio valido dentro da raiz deve ser permitido.");

            Assert.False(
                DiskNetworkReducer.IsSafeResolvedEntry(prefix + "junc", root, prefix, vol, vol, reparseDir, true, false),
                "Diretorio com FILE_ATTRIBUTE_REPARSE_POINT deve ser bloqueado.");

            Assert.False(
                DiskNetworkReducer.IsSafeResolvedEntry(prefix + "link.tmp", root, prefix, vol, vol, reparseFile, false, false),
                "Arquivo com FILE_ATTRIBUTE_REPARSE_POINT deve ser bloqueado.");

            Assert.False(
                DiskNetworkReducer.IsSafeResolvedEntry(@"\\?\UNC\server\share\file.tmp", root, prefix, vol, vol, normalFile, false, false),
                "Caminho UNC/rede deve ser bloqueado.");

            Assert.False(
                DiskNetworkReducer.IsSafeResolvedEntry(prefix + "othervol.tmp", root, prefix, 0x99999999, vol, normalFile, false, false),
                "Volume diferente (mount point) deve ser bloqueado.");

            Assert.False(
                DiskNetworkReducer.IsSafeResolvedEntry(@"\\?\C:\Users\User\AppData\Local\Temp2\evil.tmp", root, prefix, vol, vol, normalFile, false, false),
                "Ataque de prefixo irmao (Temp2 vs Temp\\) deve ser bloqueado.");

            Assert.False(
                DiskNetworkReducer.IsSafeResolvedEntry(@"\\?\C:\Windows\System32\cmd.exe", root, prefix, vol, vol, normalFile, false, false),
                "Escape para diretorio do sistema deve ser bloqueado.");

            Assert.False(
                DiskNetworkReducer.IsSafeResolvedEntry(root, root, prefix, vol, vol, normalDir, true, false),
                "A propria raiz nao pode ser aprovada quando allowEqualToRoot=false (exclusao de pasta).");

            Assert.False(
                DiskNetworkReducer.IsSafeResolvedEntry(prefix + @"..\Windows\System32\cmd.exe", root, prefix, vol, vol, normalFile, false, false),
                "Segmentos '..' devem ser rejeitados em defesa em profundidade.");
        }

        private static void CleanTemp_CriticalSystemRoots_AreExplicitlyBlocked()
        {
            DiskNetworkReducer reducer = new DiskNetworkReducer();
            string[] forbidden = new string[]
            {
                Path.GetPathRoot(Environment.SystemDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.SystemDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            };

            for (int i = 0; i < forbidden.Length; i++)
            {
                if (string.IsNullOrEmpty(forbidden[i])) continue;
                TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(forbidden[i]);
                Assert.True(res.SkippedUnsafe >= 1, "Raiz critica deve ser bloqueada: " + forbidden[i]);
                Assert.Equal(0, res.FilesDeleted, "Nenhum arquivo pode ser deletado em raiz critica: " + forbidden[i]);
            }
        }

        private static void CleanTemp_LongRelativeTree_HandledWithoutCrash()
        {
            string root = CreateWorkDir("deep");
            try
            {
                // Cria arvore profunda dentro do limite MAX_PATH para validar limpeza recursiva segura
                string cur = root;
                int createdLevels = 0;
                for (int i = 0; i < 8; i++)
                {
                    string next = Path.Combine(cur, "d" + i + "_sub");
                    if (next.Length > 230) break;
                    Directory.CreateDirectory(next);
                    cur = next;
                    createdLevels++;
                }

                string leaf = Path.Combine(cur, "leaf.tmp");
                File.WriteAllText(leaf, "folha profunda");

                DiskNetworkReducer reducer = new DiskNetworkReducer();
                TempCleanupResult res = reducer.CleanDirectoryWithinAuthorizedRoot(root);

                Assert.Equal(1, res.FilesDeleted, "Arquivo na folha profunda deve ser removido.");
                Assert.Equal(createdLevels, res.DirectoriesDeleted, "Todos os subdiretorios vazios criados devem ser removidos.");
                Assert.True(Directory.Exists(root), "Raiz deve permanecer intacta.");
            }
            finally
            {
                SafeCleanupDir(root);
            }
        }

        private static void NativeFileStructures_MatchWin32BinaryLayout()
        {
            // FILE_DISPOSITION_INFO em WinBase.h: { BOOLEAN DeleteFile; } = 1 byte
            Assert.Equal(1, Marshal.SizeOf(typeof(Kernel32Api.FILE_DISPOSITION_INFO)), "FILE_DISPOSITION_INFO deve ter exatamente 1 byte (BOOLEAN).");
            // BY_HANDLE_FILE_INFORMATION em fileapi.h: 10 DWORDs / 3 FILETIMEs = 52 bytes
            Assert.Equal(52, Marshal.SizeOf(typeof(Kernel32Api.BY_HANDLE_FILE_INFORMATION)), "BY_HANDLE_FILE_INFORMATION deve ter exatamente 52 bytes.");
        }

        private static void DeleteEmptyDir_UnsafeDirectory_BlocksDeletionAndIncrementsSkippedUnsafe()
        {
            string dir = CreateWorkDir("unsafe_del_telemetry");
            try
            {
                TempCleanupResult res = new TempCleanupResult();
                string mismatchedRoot = @"\\?\C:\SystemReduct_NonMatching_Authorized_Root";

                DiskNetworkReducer.TryDeleteEmptyDirectorySafelyByHandle(
                    dir,
                    mismatchedRoot,
                    mismatchedRoot + @"\",
                    0xDEADBEEF,
                    res);

                Assert.True(Directory.Exists(dir), "Diretorio fora da raiz autorizada NAO pode ser excluido.");
                Assert.Equal(0, res.DirectoriesDeleted, "DirectoriesDeleted deve permanecer 0.");
                Assert.Equal(1, res.SkippedUnsafe, "Rejeicao de diretorio inseguro DEVE incrementar SkippedUnsafe.");
            }
            finally
            {
                SafeCleanupDir(dir);
            }
        }

        private static void DeleteEmptyDir_UnsafeDirectory_LogsRejectionInApiLogger()
        {
            string dir = CreateWorkDir("unsafe_del_log");
            try
            {
                ApiLogger.Clear();
                TempCleanupResult res = new TempCleanupResult();
                string mismatchedRoot = @"\\?\C:\SystemReduct_NonMatching_Authorized_Root";

                DiskNetworkReducer.TryDeleteEmptyDirectorySafelyByHandle(
                    dir,
                    mismatchedRoot,
                    mismatchedRoot + @"\",
                    0xDEADBEEF,
                    res);

                List<ApiLogEntry> entries = ApiLogger.GetSnapshot();
                bool foundLog = false;
                for (int i = 0; i < entries.Count; i++)
                {
                    ApiLogEntry e = entries[i];
                    if (e.Component == "DISCO" &&
                        e.ApiCall == "DeleteEmptyDir" &&
                        !e.Success &&
                        e.Result != null &&
                        e.Result.IndexOf(dir, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        foundLog = true;
                        break;
                    }
                }

                Assert.True(Directory.Exists(dir), "Diretorio inseguro deve permanecer intacto.");
                Assert.True(foundLog, "Rejeicao de diretorio inseguro DEVE ser registrada no ApiLogger.");
            }
            finally
            {
                SafeCleanupDir(dir);
            }
        }
    }
}
