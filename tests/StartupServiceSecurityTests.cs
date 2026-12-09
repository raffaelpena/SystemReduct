using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SystemReduct.Native;
using SystemReduct.Services;

namespace SystemReduct.Tests
{
    public static class StartupServiceSecurityTests
    {
        private const string Suite = "StartupServiceSecurityTests";

        private static readonly SecurityIdentifier LocalSystemSid =
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier BuiltinAdminsSid =
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier BuiltinUsersSid =
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        private static readonly SecurityIdentifier TrustedInstallerSid =
            new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        private static readonly SecurityIdentifier CreatorOwnerSid =
            new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null);

        public static void Register(TestRegistry reg)
        {
            // Regressoes existentes da Etapa 2 (processo/schtasks/XML)
            reg.AddRegression(Suite, "ResolveSchtasksPath_PointsToSystem32AndExists", ResolveSchtasksPath_PointsToSystem32AndExists);
            reg.AddRegression(Suite, "RunProcessWithTimeout_RelativePath_IsRejected", RunProcessWithTimeout_RelativePath_IsRejected);
            reg.AddRegression(Suite, "RunProcessWithTimeout_MissingExecutable_ReturnsCleanDiagnostic", RunProcessWithTimeout_MissingExecutable_ReturnsCleanDiagnostic);
            reg.AddRegression(Suite, "RunProcessWithTimeout_SimultaneousLargeStdoutAndStderr_NoDeadlock", RunProcessWithTimeout_SimultaneousLargeStdoutAndStderr_NoDeadlock);
            reg.AddRegression(Suite, "RunProcessWithTimeout_HungProcess_EnforcesTimeoutAndTerminates", RunProcessWithTimeout_HungProcess_EnforcesTimeoutAndTerminates);
            reg.AddRegression(Suite, "RunSchtasksReadOnlyQuery_UsesSystem32WithoutDeadlock", RunSchtasksReadOnlyQuery_UsesSystem32WithoutDeadlock);
            reg.AddRegression(Suite, "IsExecutableLocationTrustedForElevatedTask_RejectsUserWritableAndUncPaths", IsExecutableLocationTrustedForElevatedTask_RejectsUserWritableAndUncPaths);
            reg.AddRegression(Suite, "BuildScheduledTaskXml_EscapesSpecialCharsAndSetsHighestRunLevel", BuildScheduledTaskXml_EscapesSpecialCharsAndSetsHighestRunLevel);

            // REV-LPE-01: ACL e proprietario (1 a 6)
            reg.AddRegression(Suite, "Acl_IndividualUserWriteAce_IsRejected", Acl_IndividualUserWriteAce_IsRejected);
            reg.AddRegression(Suite, "Acl_CustomGroupWriteAce_IsRejected", Acl_CustomGroupWriteAce_IsRejected);
            reg.AddRegression(Suite, "Acl_NonPrivilegedOwner_IsRejected", Acl_NonPrivilegedOwner_IsRejected);
            reg.AddRegression(Suite, "Acl_InheritedDangerousPermissions_IsRejected", Acl_InheritedDangerousPermissions_IsRejected);
            reg.AddRegression(Suite, "Acl_DeleteSubdirectoriesAndFilesOnDir_IsRejected", Acl_DeleteSubdirectoriesAndFilesOnDir_IsRejected);
            reg.AddRegression(Suite, "Acl_StrictTrustedDescriptor_IsAcceptedOnlyWhenAllCriteriaMet", Acl_StrictTrustedDescriptor_IsAcceptedOnlyWhenAllCriteriaMet);

            // REV-LPE-02: Cadeia completa de diretorios ancestrais (7 a 10)
            reg.AddRegression(Suite, "DirectoryChain_WritableIntermediateAncestor_IsRejected", DirectoryChain_WritableIntermediateAncestor_IsRejected);
            reg.AddRegression(Suite, "DirectoryChain_ReparsePointAncestor_IsRejected", DirectoryChain_ReparsePointAncestor_IsRejected);
            reg.AddRegression(Suite, "DirectoryChain_PathOutsideProgramFiles_IsRejected", DirectoryChain_PathOutsideProgramFiles_IsRejected);
            reg.AddRegression(Suite, "DirectoryChain_PathTraversalAttempt_IsRejected", DirectoryChain_PathTraversalAttempt_IsRejected);

            // REV-LPE-03: XML protegido (11 a 17)
            reg.AddRegression(Suite, "ProtectedXml_NeverUsesUserTempDirectory", ProtectedXml_NeverUsesUserTempDirectory);
            reg.AddRegression(Suite, "ProtectedXml_DirectoryWithInadequateAcl_RefusesOperation", ProtectedXml_DirectoryWithInadequateAcl_RefusesOperation);
            reg.AddRegression(Suite, "ProtectedXml_ExistingFileWithSameName_IsNotOverwritten", ProtectedXml_ExistingFileWithSameName_IsNotOverwritten);
            reg.AddRegression(Suite, "ProtectedXml_NonAdminCannotModifyAndFileIsWriteLocked", ProtectedXml_NonAdminCannotModifyAndFileIsWriteLocked);
            reg.AddRegression(Suite, "ProtectedXml_TempFileRemovedAfterSuccess", ProtectedXml_TempFileRemovedAfterSuccess);
            reg.AddRegression(Suite, "ProtectedXml_TempFileRemovedAfterFailureAndException", ProtectedXml_TempFileRemovedAfterFailureAndException);
            reg.AddRegression(Suite, "ProtectedXml_DirectoryProtectionFailure_BlocksElevatedTaskCreation", ProtectedXml_DirectoryProtectionFailure_BlocksElevatedTaskCreation);

            // REV-STARTUP-01: Consistencia do fallback (18 a 20)
            reg.AddRegression(Suite, "Fallback_RemovesObsoleteElevatedTaskAfterConfirmingHkcu", Fallback_RemovesObsoleteElevatedTaskAfterConfirmingHkcu);
            reg.AddRegression(Suite, "Fallback_GetStatusReflectsHkcuNotElevated", Fallback_GetStatusReflectsHkcuNotElevated);
            reg.AddRegression(Suite, "Fallback_FailureToWriteHkcuPreservesExistingTaskAndAvoidsInconsistency", Fallback_FailureToWriteHkcuPreservesExistingTaskAndAvoidsInconsistency);

            // Rodada final Etapa 2: NEW-TOCTOU-02, NEW-TOCTOU-01, NEW-STARTUP-01, NEW-TEST-01, NEW-HANDLE-01
            reg.AddRegression(Suite, "ProtectedTaskTempSession_PinsAppAndTaskTempDirectoriesAgainstRenameOrDelete", ProtectedTaskTempSession_PinsAppAndTaskTempDirectoriesAgainstRenameOrDelete);
            reg.AddRegression(Suite, "GetSecurityDescriptorFromHandle_ReadsRealOwnerAndDaclWithoutPathReResolution", GetSecurityDescriptorFromHandle_ReadsRealOwnerAndDaclWithoutPathReResolution);
            reg.AddRegression(Suite, "Fallback_NonAdminWithPreexistingElevatedTask_RefusesDuplicateAndPreservesStatus", Fallback_NonAdminWithPreexistingElevatedTask_RefusesDuplicateAndPreservesStatus);
            reg.AddRegression(Suite, "Disable_NonAdminCannotRemoveElevatedTask_ReturnsFalseAndPreservesState", Disable_NonAdminCannotRemoveElevatedTask_ReturnsFalseAndPreservesState);
            reg.AddRegression(Suite, "Disable_TaskRemovalFailure_ReturnsFalseAndPreservesStatus", Disable_TaskRemovalFailure_ReturnsFalseAndPreservesStatus);
            reg.AddRegression(Suite, "Fallback_RollbackRestoresExistingRegistryValueAndKind", Fallback_RollbackRestoresExistingRegistryValueAndKind);
            reg.AddRegression(Suite, "Fallback_RollbackDistinguishesEmptyExistingValueFromMissingValue", Fallback_RollbackDistinguishesEmptyExistingValueFromMissingValue);
            reg.AddRegression(Suite, "ProtectedXml_NonNullFileSecurity_AppliesAclLocksWriteAndDeleteAndCleansUp", ProtectedXml_NonNullFileSecurity_AppliesAclLocksWriteAndDeleteAndCleansUp);
            reg.AddRegression(Suite, "ProtectedXml_RealSchtasksXmlConsumption_Integration_Conditional", ProtectedXml_RealSchtasksXmlConsumption_Integration_Conditional);
            reg.AddRegression(Suite, "WrapHandleAsReadStream_FactoryException_DisposesHandleDeterministically", WrapHandleAsReadStream_FactoryException_DisposesHandleDeterministically);
        }

        private static DirectorySecurity BuildTrustedDirSecurity(SecurityIdentifier ownerSid)
        {
            DirectorySecurity sec = new DirectorySecurity();
            sec.SetOwner(ownerSid);
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(LocalSystemSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(BuiltinAdminsSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(BuiltinUsersSid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            return sec;
        }

        private static FileSecurity BuildTrustedFileSecurity(SecurityIdentifier ownerSid)
        {
            FileSecurity sec = new FileSecurity();
            sec.SetOwner(ownerSid);
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(LocalSystemSid, FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(BuiltinAdminsSid, FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(BuiltinUsersSid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, AccessControlType.Allow));
            return sec;
        }

        private static string CreateIsolatedWorkDir(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(), "SystemReduct_StartupSec_" + tag + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void SafeCleanupDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try
            {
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
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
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

        private static void ResolveSchtasksPath_PointsToSystem32AndExists()
        {
            string resolved = StartupService.ResolveSchtasksPath();
            Assert.True(Path.IsPathRooted(resolved), "Caminho do schtasks.exe deve ser absoluto.");
            Assert.True(
                resolved.StartsWith(Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase),
                "schtasks.exe deve ser resolvido dentro de System32 (" + Environment.SystemDirectory + ").");
            Assert.True(
                resolved.EndsWith("schtasks.exe", StringComparison.OrdinalIgnoreCase),
                "Caminho resolvido deve terminar com schtasks.exe.");
            Assert.True(File.Exists(resolved), "schtasks.exe deve existir em System32.");
        }

        private static void RunProcessWithTimeout_RelativePath_IsRejected()
        {
            ProcessExecutionResult res = StartupService.RunProcessWithTimeout("cmd.exe", "/c echo hi", 2000);
            Assert.False(res.Started, "Caminho relativo nao pode ser executado.");
            Assert.Equal(-2, res.ExitCode, "Caminho relativo deve retornar ExitCode -2.");
            Assert.Contains("absoluto", res.ErrorMessage, "Mensagem deve informar exigencia de caminho absoluto.");
        }

        private static void RunProcessWithTimeout_MissingExecutable_ReturnsCleanDiagnostic()
        {
            string missing = Path.Combine(Path.GetTempPath(), "nao_existe_" + Guid.NewGuid().ToString("N") + ".exe");
            ProcessExecutionResult res = StartupService.RunProcessWithTimeout(missing, "", 2000);

            Assert.False(res.Started, "Nao deve marcar Started=true para executavel inexistente.");
            Assert.False(res.TimedOut, "Nao deve marcar TimedOut para executavel inexistente.");
            Assert.Equal(-2, res.ExitCode, "Deve retornar ExitCode -2 quando executavel nao existe.");
            Assert.Contains("nao encontrado", res.ErrorMessage, "Deve retornar mensagem de diagnostico clara.");
        }

        private static void RunProcessWithTimeout_SimultaneousLargeStdoutAndStderr_NoDeadlock()
        {
            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            string args = "/c \"for /L %i in (1,1,400) do @(echo STDOUT_LINE_%i_0123456789012345678901234567890123456789 & echo STDERR_LINE_%i_ABCDEFGHIJKLMNOPQRSTUVWXYZABCDEFGHIJKLMNOP 1>&2)\"";

            ProcessExecutionResult res = StartupService.RunProcessWithTimeout(cmdExe, args, 8000);

            Assert.True(res.Started, "Processo deveria ter iniciado.");
            Assert.False(res.TimedOut, "Leitura simultanea de stdout/stderr NAO deve causar deadlock/timeout.");
            Assert.Equal(0, res.ExitCode, "ExitCode deveria ser 0.");
            Assert.Contains("STDOUT_LINE_400", res.StandardOutput, "Deve capturar todo o stdout.");
            Assert.Contains("STDERR_LINE_400", res.StandardError, "Deve capturar todo o stderr.");
        }

        private static void RunProcessWithTimeout_HungProcess_EnforcesTimeoutAndTerminates()
        {
            string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            Assert.True(File.Exists(psExe), "powershell.exe deve existir em System32 para o teste de timeout.");

            Stopwatch sw = Stopwatch.StartNew();
            ProcessExecutionResult res = StartupService.RunProcessWithTimeout(
                psExe,
                "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 15\"",
                500);
            sw.Stop();

            Assert.True(res.Started, "Processo de teste deveria ter iniciado.");
            Assert.True(res.TimedOut, "Timeout deveria ter sido disparado.");
            Assert.True(res.KilledOnTimeout, "Processo travado deveria ter confirmado encerramento apos Kill().");
            Assert.Equal(-3, res.ExitCode, "ExitCode de timeout deve ser -3.");
            Assert.True(sw.ElapsedMilliseconds < 5000, "Timeout efetivo deve encerrar bem antes dos 15s (levou " + sw.ElapsedMilliseconds + " ms).");
            Assert.Contains("timeout", res.ErrorMessage, "Mensagem de erro deve informar timeout.");
        }

        private static void RunSchtasksReadOnlyQuery_UsesSystem32WithoutDeadlock()
        {
            string schtasksPath = StartupService.ResolveSchtasksPath();
            string fakeTask = "SystemReduct_NonExistent_Audit_Task_" + Guid.NewGuid().ToString("N");
            ProcessExecutionResult res = StartupService.RunProcessWithTimeout(schtasksPath, "/Query /TN \"" + fakeTask + "\"", 5000);

            Assert.True(res.Started, "schtasks.exe em System32 deve iniciar.");
            Assert.False(res.TimedOut, "Consulta ao schtasks.exe nao deve travar.");
            Assert.True(res.ExitCode != 0, "Tarefa inexistente deve retornar ExitCode diferente de 0.");
        }

        private static void IsExecutableLocationTrustedForElevatedTask_RejectsUserWritableAndUncPaths()
        {
            string reason;

            Assert.False(
                StartupService.IsExecutableLocationTrustedForElevatedTask("SystemReduct.exe", out reason),
                "Caminho relativo deve ser rejeitado para tarefa elevada.");

            Assert.False(
                StartupService.IsExecutableLocationTrustedForElevatedTask(@"\\server\share\SystemReduct.exe", out reason),
                "Caminho UNC deve ser rejeitado para tarefa elevada.");

            string tempExe = Path.Combine(Path.GetTempPath(), "SystemReduct_FakeTest_" + Guid.NewGuid().ToString("N") + ".exe");
            File.WriteAllText(tempExe, "dummy");
            try
            {
                Assert.False(
                    StartupService.IsExecutableLocationTrustedForElevatedTask(tempExe, out reason),
                    "Executavel em %TEMP% (gravavel por usuario comum) DEVE ser recusado para tarefa /RL HIGHEST.");
                Assert.NotNull(reason, "Motivo da recusa deve ser informado.");
            }
            finally
            {
                try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
            }
        }

        private static void BuildScheduledTaskXml_EscapesSpecialCharsAndSetsHighestRunLevel()
        {
            string trickyPath = @"C:\Program Files\My & App 'Test'\SystemReduct (x64).exe";
            string xml = StartupService.BuildScheduledTaskXml(trickyPath, "--minimized", "S-1-5-21-12345");

            XmlDocument doc = new XmlDocument();
            doc.LoadXml(xml);

            XmlNamespaceManager nsmgr = new XmlNamespaceManager(doc.NameTable);
            nsmgr.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");

            XmlNode cmdNode = doc.SelectSingleNode("//t:Actions/t:Exec/t:Command", nsmgr);
            XmlNode argsNode = doc.SelectSingleNode("//t:Actions/t:Exec/t:Arguments", nsmgr);
            XmlNode runLevelNode = doc.SelectSingleNode("//t:Principals/t:Principal/t:RunLevel", nsmgr);

            Assert.NotNull(cmdNode, "Elemento <Command> deve existir no XML.");
            Assert.Equal(trickyPath, cmdNode.InnerText, "Caminho com caracteres especiais deve ser preservado exatamente.");
            Assert.NotNull(argsNode, "Elemento <Arguments> deve existir.");
            Assert.Equal("--minimized", argsNode.InnerText, "Argumento --minimized deve ser preservado.");
            Assert.NotNull(runLevelNode, "Elemento <RunLevel> deve existir.");
            Assert.Equal("HighestAvailable", runLevelNode.InnerText, "RunLevel deve ser HighestAvailable.");
        }

        // =========================================================================
        // REV-LPE-01: ACL e Proprietario (Testes 1 a 6)
        // =========================================================================

        private static void Acl_IndividualUserWriteAce_IsRejected()
        {
            SecurityIdentifier individualUserSid = WindowsIdentity.GetCurrent().User;
            if (StartupService.IsTrustedPrivilegedSid(individualUserSid))
            {
                individualUserSid = new SecurityIdentifier("S-1-5-21-3623811015-3361044348-30300820-1001");
            }

            FileSecurity sec = BuildTrustedFileSecurity(BuiltinAdminsSid);
            sec.AddAccessRule(new FileSystemAccessRule(individualUserSid, FileSystemRights.WriteData, AccessControlType.Allow));

            string reason;
            bool ok = StartupService.ValidateSecurityDescriptorForElevatedPath(sec, false, @"C:\Program Files\App\SystemReduct.exe", out reason);

            Assert.False(ok, "ACE de escrita para usuario individual DEVE ser rejeitada.");
            Assert.Contains(individualUserSid.Value, reason, "Motivo deve identificar o SID nao privilegiado.");
        }

        private static void Acl_CustomGroupWriteAce_IsRejected()
        {
            SecurityIdentifier customGroupSid = new SecurityIdentifier("S-1-5-21-3623811015-3361044348-30300820-5555");

            // Caso 1: Modify em grupo personalizado
            DirectorySecurity secModify = BuildTrustedDirSecurity(BuiltinAdminsSid);
            secModify.AddAccessRule(new FileSystemAccessRule(
                customGroupSid,
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            string reason;
            Assert.False(
                StartupService.ValidateSecurityDescriptorForElevatedPath(secModify, true, @"C:\Program Files\App", out reason),
                "ACE Modify para grupo personalizado nao confiavel DEVE ser rejeitada.");

            // Caso 2: ChangePermissions (WRITE_DAC) sem bit Write
            DirectorySecurity secWriteDac = BuildTrustedDirSecurity(BuiltinAdminsSid);
            secWriteDac.AddAccessRule(new FileSystemAccessRule(
                customGroupSid,
                FileSystemRights.ChangePermissions,
                AccessControlType.Allow));

            Assert.False(
                StartupService.ValidateSecurityDescriptorForElevatedPath(secWriteDac, true, @"C:\Program Files\App", out reason),
                "ACE ChangePermissions (WRITE_DAC) para grupo personalizado DEVE ser rejeitada.");

            // Caso 3: TakeOwnership (WRITE_OWNER)
            FileSecurity secTakeOwn = BuildTrustedFileSecurity(BuiltinAdminsSid);
            secTakeOwn.AddAccessRule(new FileSystemAccessRule(
                customGroupSid,
                FileSystemRights.TakeOwnership,
                AccessControlType.Allow));

            Assert.False(
                StartupService.ValidateSecurityDescriptorForElevatedPath(secTakeOwn, false, @"C:\Program Files\App\SystemReduct.exe", out reason),
                "ACE TakeOwnership (WRITE_OWNER) para grupo personalizado DEVE ser rejeitada.");
        }

        private static void Acl_NonPrivilegedOwner_IsRejected()
        {
            // 1. Teste em memoria: DACL perfeita (somente SYSTEM + Admins), mas Owner nao privilegiado
            SecurityIdentifier userSid = new SecurityIdentifier("S-1-5-21-3623811015-3361044348-30300820-1002");
            FileSecurity sec = BuildTrustedFileSecurity(userSid);

            string reason;
            bool ok = StartupService.ValidateSecurityDescriptorForElevatedPath(sec, false, @"C:\Program Files\App\SystemReduct.exe", out reason);
            Assert.False(ok, "Owner nao privilegiado DEVE ser rejeitado mesmo com DACL restrita.");
            Assert.Contains("Proprietario NTFS nao confiavel", reason, "Motivo deve apontar proprietario nao confiavel.");

            // 2. Teste real em NTFS em diretorio temporario isolado (Owner real = usuario atual, se nao for SYSTEM/Admin)
            if (!StartupService.IsTrustedPrivilegedSid(WindowsIdentity.GetCurrent().User))
            {
                string workDir = CreateIsolatedWorkDir("owner");
                try
                {
                    DirectorySecurity realSec = Directory.GetAccessControl(workDir);
                    string realReason;
                    Assert.False(
                        StartupService.ValidateSecurityDescriptorForElevatedPath(realSec, true, workDir, out realReason),
                        "Pasta real criada por usuario comum deve ser rejeitada pelo Owner/ACL.");
                }
                finally
                {
                    SafeCleanupDir(workDir);
                }
            }
        }

        private static void Acl_InheritedDangerousPermissions_IsRejected()
        {
            string parentDir = CreateIsolatedWorkDir("inh_parent");
            try
            {
                string childDir = Path.Combine(parentDir, "child");

                // Aplica ACE real com ContainerInherit|ObjectInherit na pasta pai para que o NTFS gere IsInherited=true no filho
                SecurityIdentifier me = WindowsIdentity.GetCurrent().User;
                DirectorySecurity parentSec = Directory.GetAccessControl(parentDir);
                parentSec.AddAccessRule(new FileSystemAccessRule(
                    me,
                    FileSystemRights.Write,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                Directory.SetAccessControl(parentDir, parentSec);

                Directory.CreateDirectory(childDir);
                DirectorySecurity childSec = Directory.GetAccessControl(childDir);

                // Ajusta apenas o Owner na copia em memoria para isolar especificamente a verificacao da ACE herdada
                childSec.SetOwner(BuiltinAdminsSid);

                // Garante que existe ao menos uma ACE herdada real de SID nao privilegiado no ambiente
                bool foundInheritedNonTrusted = false;
                foreach (AuthorizationRule raw in childSec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    FileSystemAccessRule r = raw as FileSystemAccessRule;
                    SecurityIdentifier sid = r != null ? r.IdentityReference as SecurityIdentifier : null;
                    if (r != null && r.IsInherited && r.AccessControlType == AccessControlType.Allow &&
                        sid != null && !StartupService.IsTrustedPrivilegedSid(sid) && !sid.Equals(CreatorOwnerSid))
                    {
                        foundInheritedNonTrusted = true;
                        break;
                    }
                }
                Assert.True(foundInheritedNonTrusted, "NTFS deveria ter propagado ACE herdada real para a subpasta filha.");

                string reason;
                bool ok = StartupService.ValidateSecurityDescriptorForElevatedPath(childSec, true, childDir, out reason);
                Assert.False(ok, "Permissao perigosa herdada (IsInherited=true) DEVE ser rejeitada.");
                Assert.Contains("Inherited=True", reason, "Motivo deve registrar que a ACE rejeitada era herdada.");
            }
            finally
            {
                SafeCleanupDir(parentDir);
            }
        }

        private static void Acl_DeleteSubdirectoriesAndFilesOnDir_IsRejected()
        {
            DirectorySecurity sec = BuildTrustedDirSecurity(BuiltinAdminsSid);
            sec.AddAccessRule(new FileSystemAccessRule(
                BuiltinUsersSid,
                FileSystemRights.DeleteSubdirectoriesAndFiles,
                AccessControlType.Allow));

            string reason;
            bool ok = StartupService.ValidateSecurityDescriptorForElevatedPath(sec, true, @"C:\Program Files\App", out reason);

            Assert.False(ok, "Permissao DeleteSubdirectoriesAndFiles em diretorio para Users DEVE ser rejeitada.");
            Assert.Contains("0x00100040", reason, "Motivo deve identificar a mascara Synchronize|DeleteSubdirectoriesAndFiles (0x00100040).");
        }

        private static void Acl_StrictTrustedDescriptor_IsAcceptedOnlyWhenAllCriteriaMet()
        {
            // 1. Descritor padrao confiavel (similar a C:\Program Files com CREATOR OWNER InheritOnly)
            DirectorySecurity goodDir = BuildTrustedDirSecurity(TrustedInstallerSid);
            goodDir.AddAccessRule(new FileSystemAccessRule(
                CreatorOwnerSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.InheritOnly,
                AccessControlType.Allow));

            string reason;
            Assert.True(
                StartupService.ValidateSecurityDescriptorForElevatedPath(goodDir, true, @"C:\Program Files\App", out reason),
                "ACL confiavel padrao (TrustedInstaller + SYSTEM + Admins + Users ReadAndExecute + CREATOR OWNER IO) deve ser aceita: " + (reason ?? ""));

            // 2. CREATOR OWNER sem InheritOnly deve ser rejeitado
            DirectorySecurity badCreator = BuildTrustedDirSecurity(BuiltinAdminsSid);
            badCreator.AddAccessRule(new FileSystemAccessRule(
                CreatorOwnerSid,
                FileSystemRights.FullControl,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));

            Assert.False(
                StartupService.ValidateSecurityDescriptorForElevatedPath(badCreator, true, @"C:\Program Files\App", out reason),
                "CREATOR OWNER sem flag InheritOnly deve ser rejeitado.");

            // 3. DACL vazia deve ser rejeitada
            FileSecurity emptyDacl = new FileSecurity();
            emptyDacl.SetOwner(BuiltinAdminsSid);
            emptyDacl.SetAccessRuleProtection(true, false);
            Assert.False(
                StartupService.ValidateSecurityDescriptorForElevatedPath(emptyDacl, false, @"C:\Program Files\App\a.exe", out reason),
                "DACL vazia deve ser rejeitada conservadoramente.");

            // 4. Validacao somente leitura da pasta real C:\Program Files do Windows
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(pf) && Directory.Exists(pf))
            {
                DirectorySecurity realPfSec = Directory.GetAccessControl(pf);
                Assert.True(
                    StartupService.ValidateSecurityDescriptorForElevatedPath(realPfSec, true, pf, out reason),
                    "C:\\Program Files real do Windows deve ser aceita pela validacao allowlist (motivo: " + (reason ?? "") + ").");
            }
        }

        // =========================================================================
        // REV-LPE-02: Cadeia completa de diretorios (Testes 7 a 10)
        // =========================================================================

        private static void DirectoryChain_WritableIntermediateAncestor_IsRejected()
        {
            SecurityIdentifier nonAdminUser = new SecurityIdentifier("S-1-5-21-3623811015-3361044348-30300820-1009");

            FileSecurity safeExe = BuildTrustedFileSecurity(BuiltinAdminsSid);
            DirectorySecurity safeImmediateParent = BuildTrustedDirSecurity(BuiltinAdminsSid);
            DirectorySecurity writableIntermediate = BuildTrustedDirSecurity(BuiltinAdminsSid);
            writableIntermediate.AddAccessRule(new FileSystemAccessRule(nonAdminUser, FileSystemRights.CreateDirectories | FileSystemRights.Delete, AccessControlType.Allow));
            DirectorySecurity safeRoot = BuildTrustedDirSecurity(TrustedInstallerSid);

            List<PathSecurityCheckItem> chain = new List<PathSecurityCheckItem>();
            chain.Add(new PathSecurityCheckItem { PathLabel = @"C:\Program Files\Vendor\App\SystemReduct.exe", Security = safeExe, IsDirectory = false });
            chain.Add(new PathSecurityCheckItem { PathLabel = @"C:\Program Files\Vendor\App", Security = safeImmediateParent, IsDirectory = true });
            chain.Add(new PathSecurityCheckItem { PathLabel = @"C:\Program Files\Vendor", Security = writableIntermediate, IsDirectory = true });
            chain.Add(new PathSecurityCheckItem { PathLabel = @"C:\Program Files", Security = safeRoot, IsDirectory = true });

            string reason;
            bool ok = StartupService.ValidateDirectoryChainSecurities(chain, out reason);

            Assert.False(ok, "Diretorio ancestral intermediario gravavel DEVE invalidar toda a cadeia mesmo com exe e pai seguros.");
            Assert.Contains(@"C:\Program Files\Vendor", reason, "Motivo deve apontar o ancestral intermediario comprometido.");
        }

        private static void DirectoryChain_ReparsePointAncestor_IsRejected()
        {
            string workRoot = CreateIsolatedWorkDir("chain_junc");
            try
            {
                string trustedRoot = Path.Combine(workRoot, "TrustedRoot");
                string realVendor = Path.Combine(trustedRoot, "RealVendor");
                string appDir = Path.Combine(realVendor, "App");
                Directory.CreateDirectory(appDir);

                string realExe = Path.Combine(appDir, "SystemReduct.exe");
                File.WriteAllText(realExe, "binary");

                // Caminho legitimo sem reparse point (validateAcls=false para isolar teste de handles/reparse em temp)
                string canonical;
                string reason;
                Assert.True(
                    StartupService.TryValidateExecutableLocationWithinTrustedRoots(realExe, new string[] { trustedRoot }, false, out canonical, out reason),
                    "Caminho real sem reparse point deveria passar na checagem estrutural: " + (reason ?? ""));

                // Cria junction ancestral TrustedRoot\JuncVendor -> TrustedRoot\RealVendor
                string juncVendor = Path.Combine(trustedRoot, "JuncVendor");
                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                ProcessExecutionResult mk = StartupService.RunProcessWithTimeout(
                    cmdExe,
                    string.Format("/c mklink /J \"{0}\" \"{1}\"", juncVendor, realVendor),
                    5000);

                if (mk.ExitCode != 0 || !Directory.Exists(juncVendor))
                {
                    throw new TestSkippedException("Ambiente atual nao permitiu criar junction via mklink /J: " + mk.CombinedOutput);
                }

                string exeViaJunction = Path.Combine(Path.Combine(juncVendor, "App"), "SystemReduct.exe");
                bool okViaJunction = StartupService.TryValidateExecutableLocationWithinTrustedRoots(
                    exeViaJunction,
                    new string[] { trustedRoot },
                    false,
                    out canonical,
                    out reason);

                Assert.False(okViaJunction, "Caminho passando por diretorio ancestral ReparsePoint/junction DEVE ser rejeitado.");
                Assert.NotNull(reason, "Motivo da recusa do reparse point deve ser informado.");
            }
            finally
            {
                SafeCleanupDir(workRoot);
            }
        }

        private static void DirectoryChain_PathOutsideProgramFiles_IsRejected()
        {
            string workDir = CreateIsolatedWorkDir("outside_pf");
            try
            {
                string exe = Path.Combine(workDir, "SystemReduct.exe");
                File.WriteAllText(exe, "dummy");

                string reason;
                bool ok = StartupService.IsExecutableLocationTrustedForElevatedTask(exe, out reason);
                Assert.False(ok, "Executavel fora de Program Files DEVE ser rejeitado.");
                Assert.NotNull(reason, "Motivo da recusa deve ser informado.");
            }
            finally
            {
                SafeCleanupDir(workDir);
            }
        }

        private static void DirectoryChain_PathTraversalAttempt_IsRejected()
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string traversalPath = pf + @"\SystemReduct\..\..\Windows\System32\cmd.exe";

            string reason;
            bool ok = StartupService.IsExecutableLocationTrustedForElevatedTask(traversalPath, out reason);

            Assert.False(ok, "Caminho com tentativa de traversal ('..') DEVE ser rejeitado.");
            Assert.Contains("traversal", reason, "Motivo deve indicar bloqueio de traversal.");
        }

        // =========================================================================
        // REV-LPE-03: XML Protegido (Testes 11 a 17)
        // =========================================================================

        private static void ProtectedXml_NeverUsesUserTempDirectory()
        {
            string protectedDir = StartupService.GetProtectedTaskTempDirectoryPath();
            string userTemp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\');
            string programData = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)).TrimEnd('\\');

            Assert.True(Path.IsPathRooted(protectedDir), "Diretorio protegido de XML deve ser absoluto.");
            Assert.True(
                protectedDir.StartsWith(programData + @"\", StringComparison.OrdinalIgnoreCase),
                "Diretorio protegido deve residir sob %ProgramData% (" + protectedDir + ").");
            Assert.False(
                protectedDir.StartsWith(userTemp + @"\", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(protectedDir.TrimEnd('\\'), userTemp, StringComparison.OrdinalIgnoreCase),
                "Diretorio protegido NUNCA pode residir sob %TEMP% do usuario.");

            // Tentar preparar uma pasta sob %TEMP% com enforceStrictAdminAcl=true deve ser explicitamente recusado
            string canonical;
            uint vol;
            string reason;
            bool ok = StartupService.TryPrepareProtectedTaskTempDirectory(
                userTemp,
                Path.Combine(userTemp, "SystemReduct"),
                Path.Combine(Path.Combine(userTemp, "SystemReduct"), "TaskTemp"),
                true,
                out canonical,
                out vol,
                out reason);

            Assert.False(ok, "TryPrepareProtectedTaskTempDirectory deve recusar explicitamente qualquer caminho sob %TEMP%.");
            Assert.Contains("%TEMP%", reason, "Motivo deve citar bloqueio de %TEMP%.");
        }

        private static void ProtectedXml_DirectoryWithInadequateAcl_RefusesOperation()
        {
            // 1. Valida regra pura de ValidateSecurityDescriptorForAdminOnlyTemp
            DirectorySecurity withInheritance = StartupService.CreateAdminOnlyDirectorySecurity();
            withInheritance.SetOwner(BuiltinAdminsSid);
            withInheritance.SetAccessRuleProtection(false, true); // heranca habilitada = inseguro
            string reason;
            Assert.False(
                StartupService.ValidateSecurityDescriptorForAdminOnlyTemp(withInheritance, true, "TaskTemp", out reason),
                "Area protegida com heranca habilitada DEVE ser recusada.");

            DirectorySecurity withUsersRead = StartupService.CreateAdminOnlyDirectorySecurity();
            withUsersRead.SetOwner(BuiltinAdminsSid);
            withUsersRead.AddAccessRule(new FileSystemAccessRule(BuiltinUsersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            Assert.False(
                StartupService.ValidateSecurityDescriptorForAdminOnlyTemp(withUsersRead, true, "TaskTemp", out reason),
                "Area protegida com acesso de leitura para Users DEVE ser recusada.");

            DirectorySecurity validAdminOnly = StartupService.CreateAdminOnlyDirectorySecurity();
            validAdminOnly.SetOwner(BuiltinAdminsSid);
            Assert.True(
                StartupService.ValidateSecurityDescriptorForAdminOnlyTemp(validAdminOnly, true, "TaskTemp", out reason),
                "Area protegida exclusiva de SYSTEM/Administrators com heranca desabilitada deve ser aceita: " + (reason ?? ""));

            // 2. Diretorio real existente em temp (ACL inadequada para AdminOnly) deve recusar execucao sem chamar executor
            string weakDir = CreateIsolatedWorkDir("weak_xml_dir");
            try
            {
                bool executorCalled = false;
                string createdPath;
                string err;
                int code = StartupService.ExecuteWithProtectedTaskXml(
                    weakDir,
                    0,
                    "test.xml",
                    "<Task />",
                    null,
                    true,
                    delegate(string p)
                    {
                        executorCalled = true;
                        return 0;
                    },
                    out createdPath,
                    out err);

                Assert.Equal(-1, code, "Diretorio com ACL inadequada deve retornar erro (-1).");
                Assert.False(executorCalled, "Executor (schtasks) NUNCA pode ser chamado quando a ACL do diretorio falha.");
                Assert.NotNull(err, "Mensagem de recusa deve ser retornada.");
            }
            finally
            {
                SafeCleanupDir(weakDir);
            }
        }

        private static void ProtectedXml_ExistingFileWithSameName_IsNotOverwritten()
        {
            string dir = CreateIsolatedWorkDir("no_overwrite");
            try
            {
                string fixedName = "existing_task.xml";
                string existingPath = Path.Combine(dir, fixedName);
                const string sentinel = "CONTEUDO_ORIGINAL_INTOCADO";
                File.WriteAllText(existingPath, sentinel);

                bool executorCalled = false;
                string createdPath;
                string err;
                int code = StartupService.ExecuteWithProtectedTaskXml(
                    dir,
                    0,
                    fixedName,
                    "<Task>novo</Task>",
                    null,
                    false,
                    delegate(string p)
                    {
                        executorCalled = true;
                        return 0;
                    },
                    out createdPath,
                    out err);

                Assert.Equal(-1, code, "Colisao com arquivo existente deve falhar (CreateNew).");
                Assert.False(executorCalled, "Executor nao pode rodar quando ha colisao de nome.");
                Assert.True(File.Exists(existingPath), "Arquivo pre-existente NAO pode ser excluido no finally.");
                Assert.Equal(sentinel, File.ReadAllText(existingPath), "Arquivo pre-existente NAO pode ser sobrescrito.");
            }
            finally
            {
                SafeCleanupDir(dir);
            }
        }

        private static void ProtectedXml_NonAdminCannotModifyAndFileIsWriteLocked()
        {
            // 1. Verifica que o FileSecurity gerado para o XML bloqueia qualquer SID nao administrativo
            FileSecurity xmlSec = StartupService.CreateAdminOnlyFileSecurity();
            xmlSec.SetOwner(BuiltinAdminsSid);
            string reason;
            Assert.True(
                StartupService.ValidateSecurityDescriptorForAdminOnlyTemp(xmlSec, false, "task.xml", out reason),
                "FileSecurity do XML deve passar na validacao estrita Admin/SYSTEM: " + (reason ?? ""));

            // 2. Verifica trava de handle (FILE_SHARE_READ apenas): escrita bloqueada enquanto leitura pelo schtasks funciona
            string dir = CreateIsolatedWorkDir("write_lock");
            try
            {
                bool writeBlocked = false;
                bool readAllowed = false;
                string createdPath;
                string err;
                int code = StartupService.ExecuteWithProtectedTaskXml(
                    dir,
                    0,
                    "locked_" + Guid.NewGuid().ToString("N") + ".xml",
                    StartupService.BuildScheduledTaskXml(@"C:\Program Files\SystemReduct\SystemReduct.exe", "--minimized", ""),
                    null,
                    false,
                    delegate(string xmlPath)
                    {
                        // Tentativa de escrita concorrente DEVE falhar
                        try
                        {
                            using (FileStream w = new FileStream(xmlPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                            {
                                w.WriteByte(0x41);
                            }
                        }
                        catch (IOException)
                        {
                            writeBlocked = true;
                        }

                        // Leitura concorrente (como schtasks.exe) DEVE funcionar
                        using (FileStream r = new FileStream(xmlPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            readAllowed = r.Length > 0;
                        }

                        return 0;
                    },
                    out createdPath,
                    out err);

                Assert.Equal(0, code, "Execucao com XML travado para leitura deveria retornar 0: " + (err ?? ""));
                Assert.True(writeBlocked, "Abertura para escrita no XML durante a execucao DEVE ser bloqueada.");
                Assert.True(readAllowed, "Leitura somente-leitura do XML (schtasks) DEVE permanecer permitida.");
            }
            finally
            {
                SafeCleanupDir(dir);
            }
        }

        private static void ProtectedXml_TempFileRemovedAfterSuccess()
        {
            string dir = CreateIsolatedWorkDir("cleanup_ok");
            try
            {
                bool existedDuringExec = false;
                string createdPath;
                string err;
                int code = StartupService.ExecuteWithProtectedTaskXml(
                    dir,
                    0,
                    "ok_" + Guid.NewGuid().ToString("N") + ".xml",
                    "<Task />",
                    null,
                    false,
                    delegate(string xmlPath)
                    {
                        existedDuringExec = File.Exists(xmlPath);
                        return 0;
                    },
                    out createdPath,
                    out err);

                Assert.Equal(0, code, "Executor retornou sucesso.");
                Assert.True(existedDuringExec, "Arquivo XML deve existir durante a execucao.");
                Assert.False(File.Exists(createdPath), "Arquivo XML temporario DEVE ser removido apos sucesso.");
            }
            finally
            {
                SafeCleanupDir(dir);
            }
        }

        private static void ProtectedXml_TempFileRemovedAfterFailureAndException()
        {
            string dir = CreateIsolatedWorkDir("cleanup_fail");
            try
            {
                // Caso A: executor retorna codigo de erro
                string createdFailPath;
                string errA;
                int codeA = StartupService.ExecuteWithProtectedTaskXml(
                    dir,
                    0,
                    "fail_" + Guid.NewGuid().ToString("N") + ".xml",
                    "<Task />",
                    null,
                    false,
                    delegate(string xmlPath)
                    {
                        Assert.True(File.Exists(xmlPath), "XML deve existir no momento da execucao.");
                        return 5;
                    },
                    out createdFailPath,
                    out errA);

                Assert.Equal(5, codeA, "Codigo de erro do executor deve ser propagado.");
                Assert.False(File.Exists(createdFailPath), "XML temporario DEVE ser removido apos falha do executor.");

                // Caso B: executor lanca excecao
                string createdExPath;
                string errB;
                int codeB = StartupService.ExecuteWithProtectedTaskXml(
                    dir,
                    0,
                    "ex_" + Guid.NewGuid().ToString("N") + ".xml",
                    "<Task />",
                    null,
                    false,
                    delegate(string xmlPath)
                    {
                        throw new InvalidOperationException("Falha simulada no schtasks");
                    },
                    out createdExPath,
                    out errB);

                Assert.Equal(-1, codeB, "Excecao no executor deve retornar -1.");
                Assert.False(File.Exists(createdExPath), "XML temporario DEVE ser removido mesmo em caso de excecao.");
            }
            finally
            {
                SafeCleanupDir(dir);
            }
        }

        private static void ProtectedXml_DirectoryProtectionFailure_BlocksElevatedTaskCreation()
        {
            string work = CreateIsolatedWorkDir("prot_fail");
            try
            {
                string fakeRoot = Path.Combine(work, "FakeProgramData");
                string appDir = Path.Combine(fakeRoot, "SystemReduct");
                string taskTemp = Path.Combine(appDir, "TaskTemp");
                Directory.CreateDirectory(taskTemp);

                string canonical;
                uint vol;
                string reason;
                bool prepared = StartupService.TryPrepareProtectedTaskTempDirectory(
                    fakeRoot,
                    appDir,
                    taskTemp,
                    true,
                    out canonical,
                    out vol,
                    out reason);

                Assert.False(prepared, "Falha na protecao do diretorio (sob %TEMP% / ACL nao-admin) DEVE impedir prosseguimento.");
                Assert.NotNull(reason, "Motivo da falha de protecao deve ser detalhado.");

                // E no fluxo completo via backend, se CreateElevatedTask falhar por protecao de diretorio, faz fallback seguro para HKCU
                FakeStartupBackend backend = new FakeStartupBackend();
                backend.IsAdmin = true;
                backend.TrustedExe = true;
                backend.CreateTaskExitCode = -1; // simula recusa na protecao de diretorio
                backend.CreateTaskOutput = reason;

                string msg;
                bool enabled = StartupService.SetEnabled(true, @"C:\Program Files\SystemReduct\SystemReduct.exe", backend, out msg);

                Assert.True(enabled, "Quando tarefa elevada e bloqueada, fallback HKCU deve manter inicializacao funcional.");
                Assert.False(backend.HasTask, "Tarefa elevada NAO pode existir quando protecao do diretorio falha.");
                Assert.True(backend.HasRegistryRun, "Fallback HKCU\\Run deve estar ativo.");
            }
            finally
            {
                SafeCleanupDir(work);
            }
        }

        // =========================================================================
        // REV-STARTUP-01: Consistencia do Fallback (Testes 18 a 20)
        // =========================================================================

        private static void Fallback_RemovesObsoleteElevatedTaskAfterConfirmingHkcu()
        {
            FakeStartupBackend backend = new FakeStartupBackend();
            backend.IsAdmin = true;
            backend.TrustedExe = false; // executavel movido para pasta gravavel
            backend.TrustRejectReason = "Fora de Program Files";
            backend.HasTask = true; // tarefa elevada antiga apontando para caminho anterior
            backend.HasRegistryRun = false;

            string msg;
            bool ok = StartupService.SetEnabled(true, @"C:\Users\User\Downloads\SystemReduct.exe", backend, out msg);

            Assert.True(ok, "Fallback para HKCU\\Run deve concluir com sucesso.");
            Assert.True(backend.HasRegistryRun, "Chave HKCU\\Run deve ter sido configurada.");
            Assert.Contains("Downloads\\SystemReduct.exe", backend.RegistryCommand, "HKCU\\Run deve apontar para o novo executavel.");
            Assert.False(backend.HasTask, "Tarefa elevada obsoleta DEVE ser removida apos confirmar fallback HKCU.");

            // Confirma ordem segura: gravar HKCU primeiro, deletar tarefa antiga depois
            int idxSetReg = backend.CallOrder.IndexOf("SetRegistryRun");
            int idxDelTask = backend.CallOrder.IndexOf("DeleteScheduledTask");
            Assert.True(idxSetReg >= 0 && idxDelTask > idxSetReg, "HKCU\\Run deve ser gravado ANTES de remover a tarefa agendada antiga.");
        }

        private static void Fallback_GetStatusReflectsHkcuNotElevated()
        {
            FakeStartupBackend backend = new FakeStartupBackend();
            backend.IsAdmin = true;
            backend.TrustedExe = false;
            backend.TrustRejectReason = "Fora de Program Files";
            backend.HasTask = true;

            string msg;
            Assert.True(StartupService.SetEnabled(true, @"C:\Temp\SystemReduct.exe", backend, out msg), "Fallback deveria ter sucedido.");

            StartupStatus status = StartupService.GetStatus(backend);
            Assert.True(status.IsEnabled, "Status deve indicar inicializacao ativada.");
            Assert.False(status.IsElevatedTask, "Status NAO pode indicar tarefa elevada quando fallback HKCU esta ativo.");
            Assert.Contains("HKCU\\Run", status.ModeDescription, "Descricao do modo deve informar HKCU\\Run.");
            Assert.Contains("HKCU\\Run", msg, "Mensagem ao usuario deve informar claramente que esta usando HKCU\\Run.");
        }

        private static void Fallback_FailureToWriteHkcuPreservesExistingTaskAndAvoidsInconsistency()
        {
            // Cenario A: falha ao gravar HKCU\Run -> NAO remove tarefa antiga valida
            FakeStartupBackend backendA = new FakeStartupBackend();
            backendA.IsAdmin = true;
            backendA.TrustedExe = false;
            backendA.HasTask = true;
            backendA.FailSetRegistryRun = true;

            string msgA;
            bool okA = StartupService.SetEnabled(true, @"C:\Users\User\Desktop\SystemReduct.exe", backendA, out msgA);

            Assert.False(okA, "Falha ao gravar HKCU\\Run deve retornar false.");
            Assert.True(backendA.HasTask, "Tarefa existente valida NAO pode ser removida se o fallback HKCU falhar.");
            Assert.Equal(-1, backendA.CallOrder.IndexOf("DeleteScheduledTask"), "DeleteScheduledTask nao deve ser chamado quando SetRegistryRun falha.");

            // Cenario B: HKCU\Run gravado, mas falha ao remover tarefa antiga -> reverte HKCU\Run para evitar duplicidade/inconsistencia
            FakeStartupBackend backendB = new FakeStartupBackend();
            backendB.IsAdmin = true;
            backendB.TrustedExe = false;
            backendB.HasTask = true;
            backendB.HasRegistryRun = false;
            backendB.FailDeleteScheduledTask = true;

            string msgB;
            bool okB = StartupService.SetEnabled(true, @"C:\Users\User\Desktop\SystemReduct.exe", backendB, out msgB);

            Assert.False(okB, "Falha ao remover tarefa antiga deve retornar false para nao enganar o usuario.");
            Assert.True(backendB.HasTask, "Tarefa antiga permaneceu no sistema.");
            Assert.False(backendB.HasRegistryRun, "HKCU\\Run recem-criado deve ser revertido quando a remocao da tarefa antiga falha.");
        }

        // =========================================================================
        // Rodada Final Etapa 2: NEW-TOCTOU-02, NEW-TOCTOU-01, NEW-STARTUP-01, NEW-TEST-01, NEW-HANDLE-01
        // =========================================================================

        private static void ProtectedTaskTempSession_PinsAppAndTaskTempDirectoriesAgainstRenameOrDelete()
        {
            string work = CreateIsolatedWorkDir("pin_session");
            try
            {
                string fakeRoot = Path.Combine(work, "Root");
                string appDir = Path.Combine(fakeRoot, "SystemReduct");
                string taskTemp = Path.Combine(appDir, "TaskTemp");
                Directory.CreateDirectory(fakeRoot);

                ProtectedTaskTempSession session;
                string reason;
                bool ok = StartupService.TryOpenProtectedTaskTempSession(
                    fakeRoot,
                    appDir,
                    taskTemp,
                    false,
                    out session,
                    out reason);

                Assert.True(ok, "TryOpenProtectedTaskTempSession deveria abrir sessao em diretorio isolado: " + (reason ?? ""));
                Assert.NotNull(session, "Sessao deve ser retornada.");

                using (session)
                {
                    // Enquanto a sessao estiver aberta (sem FILE_SHARE_DELETE), renomear ou excluir appDir/taskTemp DEVE falhar
                    bool appRenameBlocked = false;
                    try { Directory.Move(appDir, Path.Combine(fakeRoot, "SystemReduct_Moved")); }
                    catch (IOException) { appRenameBlocked = true; }
                    Assert.True(appRenameBlocked, "Renomeacao de appDir durante sessao fixada DEVE ser bloqueada pelo kernel.");

                    bool tempRenameBlocked = false;
                    try { Directory.Move(taskTemp, Path.Combine(appDir, "TaskTemp_Moved")); }
                    catch (IOException) { tempRenameBlocked = true; }
                    Assert.True(tempRenameBlocked, "Renomeacao de TaskTemp durante sessao fixada DEVE ser bloqueada pelo kernel.");

                    bool tempDeleteBlocked = false;
                    try { Directory.Delete(taskTemp, false); }
                    catch (IOException) { tempDeleteBlocked = true; }
                    Assert.True(tempDeleteBlocked, "Exclusao de TaskTemp durante sessao fixada DEVE ser bloqueada pelo kernel.");
                }

                // Apos Dispose, um handle externo com DELETE aberto em appDir deve fazer TryOpenProtectedTaskTempSession recusar
                IntPtr attackerDelHandle = Kernel32Api.CreateFileW(
                    appDir,
                    Kernel32Api.DELETE_ACCESS,
                    Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    Kernel32Api.OPEN_EXISTING,
                    Kernel32Api.FILE_FLAG_BACKUP_SEMANTICS | Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                    IntPtr.Zero);

                Assert.True(attackerDelHandle != IntPtr.Zero && attackerDelHandle != Kernel32Api.INVALID_HANDLE_VALUE, "Handle de teste DELETE deveria abrir em appDir.");
                try
                {
                    ProtectedTaskTempSession blockedSession;
                    string blockedReason;
                    bool openedWhileDeleteHeld = StartupService.TryOpenProtectedTaskTempSession(
                        fakeRoot,
                        appDir,
                        taskTemp,
                        false,
                        out blockedSession,
                        out blockedReason);

                    if (blockedSession != null) blockedSession.Dispose();
                    Assert.False(openedWhileDeleteHeld, "Sessao NAO pode abrir se outro handle ja detiver acesso DELETE sobre appDir (ERROR_SHARING_VIOLATION).");
                    Assert.NotNull(blockedReason, "Motivo da recusa por conflito de compartilhamento deve ser informado.");
                }
                finally
                {
                    Kernel32Api.CloseHandle(attackerDelHandle);
                }
            }
            finally
            {
                SafeCleanupDir(work);
            }
        }

        private static void GetSecurityDescriptorFromHandle_ReadsRealOwnerAndDaclWithoutPathReResolution()
        {
            string work = CreateIsolatedWorkDir("sd_handle");
            try
            {
                string filePath = Path.Combine(work, "probe.txt");
                File.WriteAllText(filePath, "handle acl check");

                IntPtr hFile = Kernel32Api.CreateFileW(
                    filePath,
                    Kernel32Api.FILE_READ_ATTRIBUTES | Kernel32Api.READ_CONTROL,
                    Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    Kernel32Api.OPEN_EXISTING,
                    Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                    IntPtr.Zero);

                Assert.True(hFile != IntPtr.Zero && hFile != Kernel32Api.INVALID_HANDLE_VALUE, "CreateFileW com READ_CONTROL deveria abrir o arquivo.");
                try
                {
                    FileSystemSecurity sec;
                    int win32Err;
                    bool ok = Kernel32Api.TryGetSecurityDescriptorFromHandle(hFile, false, out sec, out win32Err);
                    Assert.True(ok, "TryGetSecurityDescriptorFromHandle falhou com Win32=" + win32Err);
                    Assert.NotNull(sec, "FileSystemSecurity deve ser preenchido.");

                    SecurityIdentifier owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                    Assert.NotNull(owner, "Owner lido do handle nao pode ser nulo.");

                    AuthorizationRuleCollection rules = sec.GetAccessRules(true, true, typeof(SecurityIdentifier));
                    Assert.True(rules != null && rules.Count > 0, "DACL lida diretamente do handle deve conter ACEs.");
                }
                finally
                {
                    Kernel32Api.CloseHandle(hFile);
                }
            }
            finally
            {
                SafeCleanupDir(work);
            }
        }

        private static void Fallback_NonAdminWithPreexistingElevatedTask_RefusesDuplicateAndPreservesStatus()
        {
            FakeStartupBackend backend = new FakeStartupBackend();
            backend.IsAdmin = false;
            backend.HasTask = true;
            backend.HasRegistryRun = false;

            string msg;
            bool ok = StartupService.SetEnabled(true, @"C:\Users\User\App\SystemReduct.exe", backend, out msg);

            Assert.False(ok, "Sem Admin, havendo tarefa elevada ativa, NAO deve criar segunda inicializacao nem retornar sucesso.");
            Assert.False(backend.HasRegistryRun, "HKCU\\Run NAO deve ser gravado silenciosamente em duplicidade.");
            Assert.Equal(-1, backend.CallOrder.IndexOf("SetRegistryRun"), "SetRegistryRun nao deve ser chamado.");
            Assert.True(backend.HasTask, "Tarefa elevada existente deve permanecer preservada.");

            StartupStatus st = StartupService.GetStatus(backend);
            Assert.True(st.IsEnabled, "Status deve refletir que a inicializacao continua ativa.");
            Assert.True(st.IsElevatedTask, "Status deve refletir corretamente a tarefa elevada ativa.");
        }

        private static void Disable_NonAdminCannotRemoveElevatedTask_ReturnsFalseAndPreservesState()
        {
            FakeStartupBackend backend = new FakeStartupBackend();
            backend.IsAdmin = false;
            backend.HasTask = true;
            backend.FailDeleteScheduledTask = true;
            backend.HasRegistryRun = true;
            backend.RegistryCommand = "\"C:\\Old\\SystemReduct.exe\" --minimized";

            string msg;
            bool ok = StartupService.SetEnabled(false, @"C:\Users\User\App\SystemReduct.exe", backend, out msg);

            Assert.False(ok, "Desativacao sem privilegio para remover tarefa elevada DEVE retornar false.");
            Assert.True(backend.HasTask, "Tarefa elevada continua ativa.");
            Assert.True(backend.HasRegistryRun, "Estado anterior de HKCU\\Run deve ser preservado quando a remocao da tarefa falha.");
            Assert.Contains("Administrador", msg, "Mensagem deve orientar execucao como Administrador.");

            StartupStatus st = StartupService.GetStatus(backend);
            Assert.True(st.IsEnabled && st.IsElevatedTask, "GetStatus() deve continuar reportando a tarefa elevada ativa.");
        }

        private static void Disable_TaskRemovalFailure_ReturnsFalseAndPreservesStatus()
        {
            FakeStartupBackend backend = new FakeStartupBackend();
            backend.IsAdmin = true;
            backend.HasTask = true;
            backend.FailDeleteScheduledTask = true;

            string msg;
            bool ok = StartupService.SetEnabled(false, @"C:\Program Files\SystemReduct\SystemReduct.exe", backend, out msg);

            Assert.False(ok, "Falha na remocao da tarefa agendada DEVE retornar false.");
            Assert.True(backend.HasTask, "Tarefa continua ativa apos falha.");

            StartupStatus st = StartupService.GetStatus(backend);
            Assert.True(st.IsEnabled && st.IsElevatedTask, "GetStatus() nao pode declarar desativado quando a tarefa continua ativa.");
        }

        private static void Fallback_RollbackRestoresExistingRegistryValueAndKind()
        {
            FakeStartupBackend backend = new FakeStartupBackend();
            backend.IsAdmin = true;
            backend.TrustedExe = false;
            backend.HasTask = true;
            backend.FailDeleteScheduledTask = true;
            backend.HasRegistryRun = true;
            backend.RegistryCommand = @"%LOCALAPPDATA%\Anterior\SystemReduct.exe --minimized";
            backend.RegistryKind = RegistryValueKind.ExpandString;

            string msg;
            bool ok = StartupService.SetEnabled(true, @"C:\Users\User\Downloads\SystemReduct.exe", backend, out msg);

            Assert.False(ok, "Falha ao remover tarefa elevada deve retornar false.");
            Assert.True(backend.HasRegistryRun, "Valor pre-existente em HKCU\\Run deve continuar existindo apos rollback.");
            Assert.Equal(@"%LOCALAPPDATA%\Anterior\SystemReduct.exe --minimized", backend.RegistryCommand, "Conteudo original de HKCU\\Run DEVE ser restaurado exatamente.");
            Assert.Equal(RegistryValueKind.ExpandString, backend.RegistryKind, "Tipo RegistryValueKind original DEVE ser preservado no rollback.");

            StartupStatus st = StartupService.GetStatus(backend);
            Assert.True(st.IsEnabled && st.IsElevatedTask, "GetStatus() deve refletir a tarefa elevada ainda ativa.");
        }

        private static void Fallback_RollbackDistinguishesEmptyExistingValueFromMissingValue()
        {
            // Caso A: valor existente vazio ("") deve permanecer existente e vazio apos rollback
            FakeStartupBackend backendEmpty = new FakeStartupBackend();
            backendEmpty.IsAdmin = true;
            backendEmpty.TrustedExe = false;
            backendEmpty.HasTask = true;
            backendEmpty.FailDeleteScheduledTask = true;
            backendEmpty.HasRegistryRun = true;
            backendEmpty.RegistryCommand = "";
            backendEmpty.RegistryKind = RegistryValueKind.String;

            string msgEmpty;
            Assert.False(StartupService.SetEnabled(true, @"C:\Users\User\App\SystemReduct.exe", backendEmpty, out msgEmpty), "Deveria falhar na remocao da tarefa.");
            Assert.True(backendEmpty.HasRegistryRun, "Valor existente vazio NAO deve ser deletado no rollback.");
            Assert.Equal("", backendEmpty.RegistryCommand, "Valor vazio original deve ser restaurado.");
            Assert.Equal(RegistryValueKind.String, backendEmpty.RegistryKind, "Tipo original do valor vazio deve ser mantido.");

            // Caso B: valor inexistente nao deve existir apos rollback
            FakeStartupBackend backendMissing = new FakeStartupBackend();
            backendMissing.IsAdmin = true;
            backendMissing.TrustedExe = false;
            backendMissing.HasTask = true;
            backendMissing.FailDeleteScheduledTask = true;
            backendMissing.HasRegistryRun = false;

            string msgMissing;
            Assert.False(StartupService.SetEnabled(true, @"C:\Users\User\App\SystemReduct.exe", backendMissing, out msgMissing), "Deveria falhar na remocao da tarefa.");
            Assert.False(backendMissing.HasRegistryRun, "Valor que nao existia antes DEVE ser removido no rollback.");
        }

        private static void ProtectedXml_NonNullFileSecurity_AppliesAclLocksWriteAndDeleteAndCleansUp()
        {
            string dir = CreateIsolatedWorkDir("real_filesec");
            try
            {
                SecurityIdentifier me = WindowsIdentity.GetCurrent().User;
                FileSecurity restrictedSec = new FileSecurity();
                restrictedSec.SetAccessRuleProtection(true, false);
                restrictedSec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
                restrictedSec.AddAccessRule(new FileSystemAccessRule(LocalSystemSid, FileSystemRights.FullControl, AccessControlType.Allow));
                restrictedSec.AddAccessRule(new FileSystemAccessRule(BuiltinAdminsSid, FileSystemRights.FullControl, AccessControlType.Allow));

                string xmlText = StartupService.BuildScheduledTaskXml(@"C:\Program Files\SystemReduct\SystemReduct.exe", "--minimized", me.Value);
                byte[] preamble = Encoding.Unicode.GetPreamble();
                byte[] body = Encoding.Unicode.GetBytes(xmlText);
                byte[] expectedBytes = new byte[preamble.Length + body.Length];
                Buffer.BlockCopy(preamble, 0, expectedBytes, 0, preamble.Length);
                Buffer.BlockCopy(body, 0, expectedBytes, preamble.Length, body.Length);
                byte[] expectedHash;
                using (SHA256 sha = SHA256.Create())
                {
                    expectedHash = sha.ComputeHash(expectedBytes);
                }

                // 1. Sucesso: exercita fileSecurity != null, verifica ACL real no disco, bloqueio de escrita/exclusao e hash
                bool aclProtected = false;
                bool usersAbsent = true;
                bool writeBlocked = false;
                bool deleteBlocked = false;
                bool hashMatched = false;

                string createdOk;
                string errOk;
                int codeOk = StartupService.ExecuteWithProtectedTaskXml(
                    dir,
                    0,
                    "sec_ok_" + Guid.NewGuid().ToString("N") + ".xml",
                    xmlText,
                    restrictedSec,
                    false,
                    delegate(string xmlPath)
                    {
                        FileSecurity actual = File.GetAccessControl(xmlPath);
                        aclProtected = actual.AreAccessRulesProtected;
                        foreach (AuthorizationRule raw in actual.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                        {
                            FileSystemAccessRule r = raw as FileSystemAccessRule;
                            SecurityIdentifier sid = r != null ? r.IdentityReference as SecurityIdentifier : null;
                            if (sid != null && sid.Equals(BuiltinUsersSid)) usersAbsent = false;
                        }

                        try
                        {
                            using (FileStream w = new FileStream(xmlPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                            {
                                w.WriteByte(0x58);
                            }
                        }
                        catch (IOException) { writeBlocked = true; }

                        try
                        {
                            File.Delete(xmlPath);
                        }
                        catch (IOException) { deleteBlocked = true; }

                        using (FileStream r = new FileStream(xmlPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                        using (SHA256 sha = SHA256.Create())
                        {
                            byte[] readHash = sha.ComputeHash(r);
                            hashMatched = readHash.Length == expectedHash.Length;
                            for (int i = 0; hashMatched && i < readHash.Length; i++)
                            {
                                if (readHash[i] != expectedHash[i]) hashMatched = false;
                            }
                        }
                        return 0;
                    },
                    out createdOk,
                    out errOk);

                Assert.Equal(0, codeOk, "Execucao com fileSecurity != null deveria retornar 0: " + (errOk ?? ""));
                Assert.True(aclProtected, "XML criado com fileSecurity != null DEVE ter heranca desabilitada (AreAccessRulesProtected=true).");
                Assert.True(usersAbsent, "XML criado com fileSecurity != null NAO pode conceder acesso a BUILTIN\\Users.");
                Assert.True(writeBlocked, "Tentativa de escrita concorrente no XML DEVE ser bloqueada.");
                Assert.True(deleteBlocked, "Tentativa de exclusao concorrente do XML DEVE ser bloqueada (sem FILE_SHARE_DELETE).");
                Assert.True(hashMatched, "Hash SHA-256 lido durante a execucao DEVE corresponder ao XML gravado.");
                Assert.False(File.Exists(createdOk), "XML criado com fileSecurity != null DEVE ser removido apos sucesso.");

                // 2. Falha (exit code != 0) e excecao com fileSecurity != null tambem devem limpar o arquivo
                string createdFail;
                string errFail;
                int codeFail = StartupService.ExecuteWithProtectedTaskXml(
                    dir, 0, "sec_fail_" + Guid.NewGuid().ToString("N") + ".xml", xmlText, restrictedSec, false,
                    delegate(string p) { return 7; }, out createdFail, out errFail);
                Assert.Equal(7, codeFail, "Codigo de falha deve ser propagado.");
                Assert.False(File.Exists(createdFail), "XML deve ser removido apos falha.");

                string createdEx;
                string errEx;
                int codeEx = StartupService.ExecuteWithProtectedTaskXml(
                    dir, 0, "sec_ex_" + Guid.NewGuid().ToString("N") + ".xml", xmlText, restrictedSec, false,
                    delegate(string p) { throw new InvalidOperationException("Falha simulada"); }, out createdEx, out errEx);
                Assert.Equal(-1, codeEx, "Excecao deve retornar -1.");
                Assert.False(File.Exists(createdEx), "XML deve ser removido apos excecao.");
            }
            finally
            {
                SafeCleanupDir(dir);
            }
        }

        private static void ProtectedXml_RealSchtasksXmlConsumption_Integration_Conditional()
        {
            string dir = CreateIsolatedWorkDir("schtasks_int");
            string testTaskName = "SystemReduct_SecTest_" + Guid.NewGuid().ToString("N");
            string schtasksPath = StartupService.ResolveSchtasksPath();
            bool taskCreated = false;

            try
            {
                SecurityIdentifier me = WindowsIdentity.GetCurrent().User;
                FileSecurity fileSec = MemoryReducer.IsAdministrator()
                    ? StartupService.CreateAdminOnlyFileSecurity()
                    : new FileSecurity();

                if (!MemoryReducer.IsAdministrator())
                {
                    fileSec.SetAccessRuleProtection(true, false);
                    fileSec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
                    fileSec.AddAccessRule(new FileSystemAccessRule(LocalSystemSid, FileSystemRights.FullControl, AccessControlType.Allow));
                    fileSec.AddAccessRule(new FileSystemAccessRule(BuiltinAdminsSid, FileSystemRights.FullControl, AccessControlType.Allow));
                }

                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                string xml = StartupService.BuildScheduledTaskXml(cmdExe, "/c exit 0", me.Value);

                ProcessExecutionResult createRes = null;
                string createdXml;
                string xmlErr;
                int code = StartupService.ExecuteWithProtectedTaskXml(
                    dir,
                    0,
                    "schtasks_real_" + Guid.NewGuid().ToString("N") + ".xml",
                    xml,
                    fileSec,
                    false,
                    delegate(string protectedXmlPath)
                    {
                        createRes = StartupService.RunProcessWithTimeout(
                            schtasksPath,
                            string.Format("/Create /TN \"{0}\" /XML \"{1}\" /F", testTaskName, protectedXmlPath),
                            5000);
                        return createRes.ExitCode;
                    },
                    out createdXml,
                    out xmlErr);

                Assert.False(File.Exists(createdXml), "XML de integracao com schtasks deve sempre ser removido apos execucao.");
                Assert.NotNull(createRes, "schtasks.exe deveria ter sido executado (erro XML: " + (xmlErr ?? "") + ").");
                Assert.True(createRes.Started, "schtasks.exe deve iniciar: " + createRes.CombinedOutput);
                Assert.False(createRes.TimedOut, "schtasks.exe nao deve dar timeout.");

                string combined = createRes.CombinedOutput ?? "";
                bool isSharingError =
                    combined.IndexOf("sendo usado", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    combined.IndexOf("being used", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    combined.IndexOf("sharing violation", StringComparison.OrdinalIgnoreCase) >= 0;

                Assert.False(isSharingError, "ERRO FUNCIONAL: schtasks.exe sofreu conflito de compartilhamento com FILE_SHARE_READ: " + combined);

                if (code == 0)
                {
                    taskCreated = true;
                    ProcessExecutionResult queryRes = StartupService.RunProcessWithTimeout(
                        schtasksPath,
                        "/Query /TN \"" + testTaskName + "\"",
                        5000);
                    Assert.Equal(0, queryRes.ExitCode, "Tarefa criada pelo schtasks /Create /XML deve existir no /Query.");
                    return;
                }

                bool isPrivilegeError =
                    !MemoryReducer.IsAdministrator() &&
                    (combined.IndexOf("Acesso negado", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     combined.IndexOf("Access is denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     combined.IndexOf("privil", StringComparison.OrdinalIgnoreCase) >= 0);

                if (isPrivilegeError)
                {
                    throw new TestSkippedException(string.Format(
                        "Integracao real schtasks /Create /XML (HighestAvailable) requer execucao elevada (exitCode={0}, detalhe={1}).",
                        code,
                        combined));
                }

                bool isSandboxRpcBlocked =
                    combined.IndexOf("rede inv", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    combined.IndexOf("network name", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    combined.IndexOf("RPC", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isSandboxRpcBlocked)
                {
                    throw new TestSkippedException(string.Format(
                        "Servico Task Scheduler (RPC) inacessivel no ambiente atual/sandbox (exitCode={0}, detalhe={1}).",
                        code,
                        combined));
                }

                throw new AssertionException(string.Format(
                    "Falha funcional inesperada na integracao real com schtasks.exe (exitCode={0}, detalhe={1}).",
                    code,
                    combined));
            }
            finally
            {
                if (taskCreated)
                {
                    StartupService.RunProcessWithTimeout(schtasksPath, "/Delete /TN \"" + testTaskName + "\" /F", 5000);
                }
                SafeCleanupDir(dir);
            }
        }

        private static void WrapHandleAsReadStream_FactoryException_DisposesHandleDeterministically()
        {
            string dir = CreateIsolatedWorkDir("handle_dispose");
            try
            {
                string filePath = Path.Combine(dir, "locked.xml");
                File.WriteAllText(filePath, "<Task />");

                IntPtr raw = Kernel32Api.CreateFileW(
                    filePath,
                    Kernel32Api.GENERIC_READ,
                    Kernel32Api.FILE_SHARE_READ,
                    IntPtr.Zero,
                    Kernel32Api.OPEN_EXISTING,
                    Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                    IntPtr.Zero);

                Assert.True(raw != IntPtr.Zero && raw != Kernel32Api.INVALID_HANDLE_VALUE, "CreateFileW deveria abrir o arquivo de teste.");
                SafeFileHandle safeHandle = new SafeFileHandle(raw, true);

                Assert.Throws<InvalidOperationException>(
                    delegate
                    {
                        StartupService.WrapHandleAsReadStream(
                            safeHandle,
                            delegate(SafeFileHandle h)
                            {
                                throw new InvalidOperationException("Falha simulada no construtor de FileStream");
                            });
                    },
                    "Excecao da fabrica de FileStream deve ser propagada.");

                Assert.True(safeHandle.IsClosed, "SafeFileHandle DEVE ser fechado deterministicamente em caso de excecao (sem aguardar GC).");

                // Prova a nivel de SO que o handle foi realmente liberado: exclusao imediata deve funcionar
                File.Delete(filePath);
                Assert.False(File.Exists(filePath), "Arquivo deve poder ser excluido imediatamente apos liberacao deterministica do handle.");
            }
            finally
            {
                SafeCleanupDir(dir);
            }
        }

        private class FakeStartupBackend : IStartupBackend
        {
            public bool IsAdmin;
            public bool TrustedExe;
            public string TrustRejectReason = "Nao confiavel";
            public int CreateTaskExitCode = 0;
            public string CreateTaskOutput = "";
            public bool HasTask;
            public bool HasRegistryRun;
            public string RegistryCommand;
            public RegistryValueKind RegistryKind = RegistryValueKind.String;
            public bool FailSetRegistryRun;
            public bool FailDeleteScheduledTask;
            public readonly List<string> CallOrder = new List<string>();

            public bool IsAdministrator()
            {
                return IsAdmin;
            }

            public bool IsExecutableTrusted(string exePath, out string canonicalExePath, out string reason)
            {
                canonicalExePath = exePath;
                reason = TrustedExe ? null : TrustRejectReason;
                return TrustedExe;
            }

            public int CreateElevatedTask(string canonicalExePath, out string output)
            {
                CallOrder.Add("CreateElevatedTask");
                output = CreateTaskOutput;
                if (CreateTaskExitCode == 0) HasTask = true;
                return CreateTaskExitCode;
            }

            public bool TaskExists()
            {
                return HasTask;
            }

            public bool DeleteScheduledTask()
            {
                CallOrder.Add("DeleteScheduledTask");
                if (FailDeleteScheduledTask) return false;
                if (!HasTask) return false;
                HasTask = false;
                return true;
            }

            public bool RegistryRunExists()
            {
                return HasRegistryRun;
            }

            public RegistryRunEntry GetRegistryRunEntry()
            {
                RegistryRunEntry entry = new RegistryRunEntry();
                entry.Exists = HasRegistryRun;
                entry.Value = HasRegistryRun ? (object)(RegistryCommand ?? "") : null;
                entry.ValueKind = RegistryKind;
                return entry;
            }

            public bool SetRegistryRun(string command, out string error)
            {
                CallOrder.Add("SetRegistryRun");
                if (FailSetRegistryRun)
                {
                    error = "Acesso negado simulado em HKCU\\Run";
                    return false;
                }
                error = null;
                HasRegistryRun = true;
                RegistryCommand = command;
                RegistryKind = RegistryValueKind.String;
                return true;
            }

            public bool RestoreRegistryRunEntry(RegistryRunEntry entry, out string error)
            {
                CallOrder.Add("RestoreRegistryRunEntry");
                error = null;
                if (entry == null || !entry.Exists)
                {
                    HasRegistryRun = false;
                    RegistryCommand = null;
                    RegistryKind = RegistryValueKind.String;
                    return true;
                }

                HasRegistryRun = true;
                RegistryCommand = entry.Value != null ? entry.Value.ToString() : "";
                RegistryKind = entry.ValueKind;
                return true;
            }

            public void RemoveRegistryRun()
            {
                CallOrder.Add("RemoveRegistryRun");
                HasRegistryRun = false;
                RegistryCommand = null;
            }
        }
    }
}
