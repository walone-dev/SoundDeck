using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;
using SoundDeck.Core.Models;
using SoundDeck.Core.Services;

namespace SoundDeck.Audio.Apo
{
    public sealed class ApoMicrophoneStatus
    {
        public string DeviceId { get; set; }
        public string EndpointGuid { get; set; }
        public bool IsDllFoundLocally { get; set; }
        public bool IsComRegistered { get; set; }
        public bool IsInstalledOnMicrophone { get; set; }
        public string InstalledMode { get; set; }
        public bool HasOtherApo { get; set; }
        public string OtherApoInfo { get; set; }
        public bool AudioEnhancementsDisabled { get; set; }
        public bool HasBackup { get; set; }
        public string SummaryText { get; set; }
    }

    public sealed class ApoOperationResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public bool CancelledByUser { get; set; }
    }

    [DataContract]
    internal sealed class FxPropertyBackupItem
    {
        [DataMember] public string Name { get; set; }
        [DataMember] public string Kind { get; set; }
        [DataMember] public string StringValue { get; set; }
        [DataMember] public List<string> MultiStringValue { get; set; }
        [DataMember] public int DwordValue { get; set; }
        [DataMember] public string BinaryBase64 { get; set; }
    }

    [DataContract]
    internal sealed class FxPropertiesBackupDocument
    {
        [DataMember] public string EndpointGuid { get; set; }
        [DataMember] public string CreatedUtc { get; set; }
        [DataMember] public bool ExistedBefore { get; set; }
        [DataMember] public List<FxPropertyBackupItem> Properties { get; set; }

        public FxPropertiesBackupDocument()
        {
            Properties = new List<FxPropertyBackupItem>();
        }
    }

    /// <summary>
    /// Installs, inspects, and cleanly uninstalls SoundDeckApo.dll on a Windows Capture endpoint
    /// (identical mechanism to Leppsoft Soundpad / Equalizer APO), with full registry backup/restore.
    /// </summary>
    public static class ApoInstaller
    {
        public const string ApoClsid = "{7E4A9D21-6C38-4F15-9B2E-51C8A0D4F301}";
        public const string ApoInterface0 = "{FD7F2B29-24D0-4B5C-B177-592C39F9CA10}";
        public const string EqualizerApoClsid = "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}";
        public const string UniteFxApoClsid = "{27384E53-9860-0AC3-9519-C60EBCAA2C71}";
        public const string ChildAposRegSubKey = @"SOFTWARE\SoundDeck\ChildApos";

        public const string PkeyFxAssociation = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},0";
        public const string PkeyFxPreMix = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},1";
        public const string PkeyFxStreamEffect = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},5";
        public const string PkeyFxModeEffect = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},6";
        public const string PkeyFxEndpointEffect = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7";
        public const string PkeyCompositeFxStream = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},13";
        public const string PkeyCompositeFxMode = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},14";
        public const string PkeyCompositeFxEndpoint = "{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},15";
        public const string PkeyFxTitle = "{b725f130-47ef-101a-a5f1-02608c9eebac},10";
        public const string PkeySfxStreamingModes = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},5";
        public const string PkeyMfxStreamingModes = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},6";
        public const string PkeyEfxStreamingModes = "{d3993a3f-99c2-4402-b5ec-a92a0367664b},7";
        public const string PkeyDisableSysFx = "{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5";
        public const string KsNodeTypeAny = "{00000000-0000-0000-0000-000000000000}";

        private static readonly string[] SupportedStreamingModes = new[]
        {
            "{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}", // AUDIO_SIGNALPROCESSINGMODE_DEFAULT
            "{98951333-B9CD-48B1-A0A3-FF40682D73F7}", // AUDIO_SIGNALPROCESSINGMODE_COMMUNICATIONS
            "{FC1CFC9B-B9D6-4CFA-B5E0-4BB2166878B2}", // AUDIO_SIGNALPROCESSINGMODE_SPEECH
            "{9E90EA20-B493-4FD1-A1A8-7E1361A956CF}"  // AUDIO_SIGNALPROCESSINGMODE_RAW
        };

        public static string ProgramDataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoundDeck"); }
        }

        public static string InstalledDllPath
        {
            get { return Path.Combine(ProgramDataDir, "SoundDeckApo.dll"); }
        }

        public static string BackupDirectory
        {
            get { return Path.Combine(ProgramDataDir, "apo_backups"); }
        }

        public static string FindLocalApoDllPath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new[]
            {
                Path.Combine(baseDir, "SoundDeckApo.dll"),
                Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\SoundDeck.Apo\bin\x64\SoundDeckApo.dll")),
                InstalledDllPath
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    return candidates[i];
                }
            }
            return null;
        }

        public static string ExtractEndpointGuid(string wasapiDeviceId)
        {
            if (string.IsNullOrWhiteSpace(wasapiDeviceId))
            {
                return null;
            }
            int lastBraceOpen = wasapiDeviceId.LastIndexOf('{');
            int lastBraceClose = wasapiDeviceId.LastIndexOf('}');
            if (lastBraceOpen >= 0 && lastBraceClose > lastBraceOpen)
            {
                string candidate = wasapiDeviceId.Substring(lastBraceOpen, lastBraceClose - lastBraceOpen + 1);
                Guid parsed;
                if (Guid.TryParseExact(candidate, "B", out parsed))
                {
                    return parsed.ToString("B").ToUpperInvariant();
                }
            }
            return null;
        }

        public static ApoMicrophoneStatus InspectMicrophone(string wasapiDeviceId)
        {
            var status = new ApoMicrophoneStatus
            {
                DeviceId = wasapiDeviceId ?? string.Empty,
                EndpointGuid = ExtractEndpointGuid(wasapiDeviceId),
                IsDllFoundLocally = FindLocalApoDllPath() != null
            };

            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                {
                    using (RegistryKey clsidKey = hklm.OpenSubKey(@"SOFTWARE\Classes\CLSID\" + ApoClsid + @"\InprocServer32"))
                    using (RegistryKey apoKey = hklm.OpenSubKey(@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\" + ApoClsid))
                    {
                        string dllPath = clsidKey != null ? clsidKey.GetValue(null) as string : null;
                        status.IsComRegistered = !string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath) && apoKey != null;
                    }

                    if (!string.IsNullOrEmpty(status.EndpointGuid))
                    {
                        status.HasBackup = File.Exists(GetBackupPath(status.EndpointGuid));
                        string fxPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\" + status.EndpointGuid + @"\FxProperties";
                        using (RegistryKey fxKey = hklm.OpenSubKey(fxPath))
                        {
                            if (fxKey != null)
                            {
                                InspectFxKey(fxKey, hklm, status, status.EndpointGuid);
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            if (string.IsNullOrEmpty(status.EndpointGuid))
            {
                status.SummaryText = "Выберите физический микрофон для установки APO.";
            }
            else if (!status.IsDllFoundLocally)
            {
                status.SummaryText = "Не найден модуль SoundDeckApo.dll рядом с программой.";
            }
            else if (status.IsInstalledOnMicrophone && status.IsComRegistered)
            {
                if (status.AudioEnhancementsDisabled)
                {
                    status.SummaryText = "APO установлен, но в Windows отключены «Дополнительные средства звука» для микрофона.";
                }
                else if (status.HasOtherApo)
                {
                    status.SummaryText = string.Format("Установлен на микрофон ({0}, цепочка после: {1}). Работает напрямую без VB-CABLE.", status.InstalledMode, status.OtherApoInfo);
                }
                else
                {
                    status.SummaryText = string.Format("Установлен на микрофон ({0}). Работает напрямую без VB-CABLE.", status.InstalledMode);
                }
            }
            else if (status.HasOtherApo)
            {
                status.SummaryText = string.Format("На микрофоне уже есть эффект ({0}). SoundDeck автоматически добавится после него в цепочку, не мешая его работе.", status.OtherApoInfo);
            }
            else
            {
                status.SummaryText = "APO ещё не установлен на этот микрофон. Нажмите «Установить на микрофон» (потребуются права администратора).";
            }

            return status;
        }

        internal static void InspectFxKey(RegistryKey fxKey, RegistryKey hklm, ApoMicrophoneStatus status, string endpointGuid = null)
        {
            object disableObj = fxKey.GetValue(PkeyDisableSysFx);
            if (disableObj is int && (int)disableObj != 0)
            {
                status.AudioEnhancementsDisabled = true;
            }

            string preMix = fxKey.GetValue(PkeyFxPreMix) as string;
            string sfx = fxKey.GetValue(PkeyFxStreamEffect) as string;
            string mfx = fxKey.GetValue(PkeyFxModeEffect) as string;
            string efx = fxKey.GetValue(PkeyFxEndpointEffect) as string;
            string[] compSfx = GetNonEmptyMultiString(fxKey, PkeyCompositeFxStream);
            string[] compMfx = GetNonEmptyMultiString(fxKey, PkeyCompositeFxMode);
            string[] compEfx = GetNonEmptyMultiString(fxKey, PkeyCompositeFxEndpoint);

            string wrappedChildClsid = null;
            if (hklm != null && !string.IsNullOrEmpty(endpointGuid))
            {
                wrappedChildClsid = ReadChildApoClsid(hklm, ChildAposRegSubKey, endpointGuid);
            }

            if (string.Equals(efx, ApoClsid, StringComparison.OrdinalIgnoreCase))
            {
                status.IsInstalledOnMicrophone = true;
                status.InstalledMode = "EFX (Endpoint Effect — Discord RAW / игры / OBS)";
            }
            else if (compEfx.Any(x => string.Equals(x, ApoClsid, StringComparison.OrdinalIgnoreCase)))
            {
                status.IsInstalledOnMicrophone = true;
                status.InstalledMode = "Composite EFX (цепочка Endpoint Effect)";
            }
            else if (string.Equals(preMix, ApoClsid, StringComparison.OrdinalIgnoreCase))
            {
                status.IsInstalledOnMicrophone = true;
                status.InstalledMode = !string.IsNullOrWhiteSpace(wrappedChildClsid)
                    ? "LFX (встроенная цепочка APO)"
                    : "LFX (PreMix, классический Soundpad)";
            }
            else if (compSfx.Any(x => string.Equals(x, ApoClsid, StringComparison.OrdinalIgnoreCase)))
            {
                status.IsInstalledOnMicrophone = true;
                status.InstalledMode = "Composite SFX (цепочка Stream Effect)";
            }
            else if (string.Equals(sfx, ApoClsid, StringComparison.OrdinalIgnoreCase))
            {
                status.IsInstalledOnMicrophone = true;
                status.InstalledMode = "SFX (Stream Effect)";
            }

            // Always detect other APOs (e.g. Equalizer APO, UniteFx, Realtek, NVIDIA) even when wrapped by SoundDeck
            var others = new List<string>();
            Action<string> addIfOther = delegate (string clsid)
            {
                if (!string.IsNullOrWhiteSpace(clsid) && !string.Equals(clsid, ApoClsid, StringComparison.OrdinalIgnoreCase))
                {
                    string label = hklm != null ? ResolveApoFriendlyName(hklm, clsid) : clsid;
                    if (hklm != null && !string.IsNullOrEmpty(endpointGuid) &&
                        string.Equals(clsid, UniteFxApoClsid, StringComparison.OrdinalIgnoreCase))
                    {
                        string inner = ReadUniteFxOriginalApo(hklm, endpointGuid);
                        if (!string.IsNullOrWhiteSpace(inner) && !string.Equals(inner, ApoClsid, StringComparison.OrdinalIgnoreCase))
                        {
                            label = label + " → " + ResolveApoFriendlyName(hklm, inner);
                        }
                    }
                    others.Add(label);
                }
            };

            addIfOther(preMix);
            if (!string.IsNullOrWhiteSpace(wrappedChildClsid) && string.Equals(preMix, ApoClsid, StringComparison.OrdinalIgnoreCase))
            {
                addIfOther(wrappedChildClsid);
            }
            addIfOther(sfx);
            addIfOther(mfx);
            addIfOther(efx);
            foreach (string c in compSfx) addIfOther(c);
            foreach (string c in compMfx) addIfOther(c);
            foreach (string c in compEfx) addIfOther(c);

            if (others.Count > 0)
            {
                status.HasOtherApo = true;
                status.OtherApoInfo = string.Join(", ", others.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            }
        }

        private static string ReadChildApoClsid(RegistryKey root, string childAposBasePath, string endpointGuid)
        {
            if (root == null || string.IsNullOrEmpty(childAposBasePath) || string.IsNullOrEmpty(endpointGuid))
            {
                return null;
            }
            try
            {
                using (RegistryKey k = root.OpenSubKey(childAposBasePath + @"\" + endpointGuid))
                {
                    if (k != null)
                    {
                        string val = k.GetValue("ChildClsid") as string;
                        if (!string.IsNullOrWhiteSpace(val) && !string.Equals(val, ApoClsid, StringComparison.OrdinalIgnoreCase))
                        {
                            return val.Trim();
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string ReadUniteFxOriginalApo(RegistryKey hklm, string endpointGuid)
        {
            try
            {
                using (RegistryKey k = hklm.OpenSubKey(@"SOFTWARE\Leppsoft\UniteFx\" + endpointGuid))
                {
                    if (k != null)
                    {
                        return k.GetValue("Original-Apo") as string;
                    }
                }
            }
            catch { }
            return null;
        }

        public static bool IsProcessElevated()
        {
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
            {
                var principal = new WindowsPrincipal(id);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        public static string HookModeToArg(ApoHookMode mode)
        {
            switch (mode)
            {
                case ApoHookMode.CompositeEndpointEfx: return "composite-efx";
                case ApoHookMode.StreamSfx: return "sfx";
                case ApoHookMode.LegacyLfx: return "lfx";
                default: return "efx";
            }
        }

        public static ApoHookMode ParseHookModeArg(string arg)
        {
            if (string.Equals(arg, "composite-efx", StringComparison.OrdinalIgnoreCase)) return ApoHookMode.CompositeEndpointEfx;
            if (string.Equals(arg, "sfx", StringComparison.OrdinalIgnoreCase) || string.Equals(arg, "composite", StringComparison.OrdinalIgnoreCase)) return ApoHookMode.StreamSfx;
            if (string.Equals(arg, "lfx", StringComparison.OrdinalIgnoreCase)) return ApoHookMode.LegacyLfx;
            return ApoHookMode.EndpointEfx;
        }

        public static ApoOperationResult RunElevatedInstall(string deviceId, ApoHookMode hookMode)
        {
            string args = string.Format("--apo-install \"{0}\" \"{1}\"", deviceId ?? string.Empty, HookModeToArg(hookMode));
            if (IsProcessElevated())
            {
                return InstallOnMicrophoneElevated(deviceId, hookMode);
            }
            return LaunchElevatedSelf(args);
        }

        public static ApoOperationResult RunElevatedUninstall(string deviceId)
        {
            string args = string.Format("--apo-uninstall \"{0}\"", deviceId ?? string.Empty);
            if (IsProcessElevated())
            {
                return UninstallFromMicrophoneElevated(deviceId);
            }
            return LaunchElevatedSelf(args);
        }

        private static ApoOperationResult LaunchElevatedSelf(string arguments)
        {
            string resultFile = Path.Combine(Path.GetTempPath(), "SoundDeck_apo_res_" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments + string.Format(" --apo-result \"{0}\"", resultFile),
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        return new ApoOperationResult { Success = false, Message = "Не удалось запустить процесс установки APO." };
                    }
                    bool exited = proc.WaitForExit(45000);
                    if (!exited)
                    {
                        return new ApoOperationResult { Success = false, Message = "Превышено время ожидания установки APO (45 сек). Попробуйте снова." };
                    }
                    string text = File.Exists(resultFile) ? File.ReadAllText(resultFile, Encoding.UTF8).Trim() : string.Empty;
                    bool ok = proc.ExitCode == 0;
                    if (string.IsNullOrEmpty(text))
                    {
                        text = ok ? "Операция APO успешно выполнена." : string.Format("Ошибка установки APO (код {0}).", proc.ExitCode);
                    }
                    return new ApoOperationResult { Success = ok, Message = text };
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
                {
                    return new ApoOperationResult { Success = false, CancelledByUser = true, Message = "Установка отменена пользователем (UAC)." };
                }
                return new ApoOperationResult { Success = false, Message = "Ошибка запуска с правами администратора: " + ex.Message };
            }
            catch (Exception ex)
            {
                return new ApoOperationResult { Success = false, Message = "Ошибка: " + ex.Message };
            }
            finally
            {
                try { if (File.Exists(resultFile)) File.Delete(resultFile); } catch { }
            }
        }

        public static ApoOperationResult InstallOnMicrophoneElevated(string wasapiDeviceId, ApoHookMode hookMode)
        {
            try
            {
                if (!IsProcessElevated())
                {
                    return new ApoOperationResult { Success = false, Message = "Для установки APO требуются права администратора." };
                }

                string endpointGuid = ExtractEndpointGuid(wasapiDeviceId);
                if (string.IsNullOrEmpty(endpointGuid))
                {
                    return new ApoOperationResult { Success = false, Message = "Не удалось определить GUID выбранного микрофона." };
                }

                string sourceDll = FindLocalApoDllPath();
                if (string.IsNullOrEmpty(sourceDll) || !File.Exists(sourceDll))
                {
                    return new ApoOperationResult { Success = false, Message = "Не найден файл SoundDeckApo.dll." };
                }

                Directory.CreateDirectory(ProgramDataDir);
                Directory.CreateDirectory(BackupDirectory);

                // Stop AudioSrv first so SoundDeckApo.dll is never locked during update
                TryStopAudioService();
                bool needRestartAudio = true;

                try
                {
                    if (!string.Equals(Path.GetFullPath(sourceDll), Path.GetFullPath(InstalledDllPath), StringComparison.OrdinalIgnoreCase))
                    {
                        CopyFileWithRetry(sourceDll, InstalledDllPath);
                    }
                    GrantAudioEngineReadAccess(ProgramDataDir);
                    GrantAudioEngineReadAccess(InstalledDllPath);

                    RegisterComAndApoMetadata(InstalledDllPath);

                    string fxSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\" + endpointGuid + @"\FxProperties";
                    TakeRegistryKeyOwnershipAndGrantAdmins(fxSubKey);

                    using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    using (RegistryKey fxKey = hklm.CreateSubKey(fxSubKey, RegistryKeyPermissionCheck.ReadWriteSubTree))
                    {
                        if (fxKey == null)
                        {
                            return new ApoOperationResult { Success = false, Message = "Не удалось открыть ветку реестра FxProperties микрофона." };
                        }

                        SaveBackupIfMissing(endpointGuid, fxKey);

                        bool hasLegacyLfxWarning;
                        string installedMode = ApplyInstallToFxKey(fxKey, hookMode, out hasLegacyLfxWarning, hklm, ChildAposRegSubKey, endpointGuid);

                        // Prevent circular wrapping if Equalizer APO's own PreMixChild previously pointed to SoundDeck
                        ClearCircularEqualizerApoPreMixChild(hklm, endpointGuid);

                        TryStartAudioService();
                        needRestartAudio = false;
                        System.Threading.Thread.Sleep(500);

                        string msg = string.Format("SoundDeck APO установлен на микрофон ({0}) и служба Windows Audio перезапущена.", installedMode);
                        if (hasLegacyLfxWarning)
                        {
                            msg += " Внимание: на микрофоне обнаружен другой APO в устаревшем режиме LFX.";
                        }

                        return new ApoOperationResult
                        {
                            Success = true,
                            Message = msg
                        };
                    }
                }
                finally
                {
                    if (needRestartAudio)
                    {
                        TryStartAudioService();
                    }
                }
            }
            catch (Exception ex)
            {
                TryStartAudioService();
                return new ApoOperationResult { Success = false, Message = "Ошибка установки APO: " + ex.Message };
            }
        }

        internal static string ApplyInstallToFxKey(
            RegistryKey fxKey,
            ApoHookMode hookMode,
            out bool hasLegacyLfxWarning,
            RegistryKey childApoHive = null,
            string childAposBasePath = null,
            string endpointGuid = null)
        {
            hasLegacyLfxWarning = false;

            // Detect any existing LFX (,1) APO BEFORE removing our own CLSID, and also check if we already wrapped one
            string currentPreMix = fxKey.GetValue(PkeyFxPreMix) as string;
            string wrappedChild = null;
            if (!string.IsNullOrWhiteSpace(currentPreMix) && !string.Equals(currentPreMix, ApoClsid, StringComparison.OrdinalIgnoreCase))
            {
                wrappedChild = currentPreMix.Trim();
            }
            else if (childApoHive != null && !string.IsNullOrEmpty(childAposBasePath) && !string.IsNullOrEmpty(endpointGuid))
            {
                wrappedChild = ReadChildApoClsid(childApoHive, childAposBasePath, endpointGuid);
            }

            // Remove only our CLSID from all slots first so re-installing / switching modes
            // always places SoundDeck strictly AFTER all other APOs without duplicating or deleting them.
            RemoveOurClsidFromAllSlots(fxKey);

            // Preserve existing Association & Title set by other APOs (e.g. Equalizer APO / OEM drivers)
            if (string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxAssociation) as string))
            {
                fxKey.SetValue(PkeyFxAssociation, KsNodeTypeAny, RegistryValueKind.String);
            }
            if (fxKey.GetValue(PkeyFxTitle) == null)
            {
                fxKey.SetValue(PkeyFxTitle, "SoundDeck APO", RegistryValueKind.String);
            }
            fxKey.DeleteValue(PkeyDisableSysFx, false);

            bool hasOtherSfx = !string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxStreamEffect) as string)
                || GetNonEmptyMultiString(fxKey, PkeyCompositeFxStream).Length > 0;
            bool hasOtherEfx = !string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxEndpointEffect) as string)
                || GetNonEmptyMultiString(fxKey, PkeyCompositeFxEndpoint).Length > 0;

            string installedMode;

            // CRITICAL WINDOWS RULE:
            // If an upstream APO (e.g., Equalizer APO or Soundpad UniteFx) occupies legacy LFX (,1)
            // and NO modern SFX/EFX APO is present, writing SFX/EFX would make Windows completely IGNORE ,1!
            // Instead, just like Soundpad (UniteFx), stay cleanly in LFX (,1) and wrap the upstream APO
            // in-process inside SoundDeckApo.dll so it runs FIRST and SoundDeck mixes strictly AFTER it.
            if (!string.IsNullOrWhiteSpace(wrappedChild) && !hasOtherSfx && !hasOtherEfx &&
                childApoHive != null && !string.IsNullOrEmpty(childAposBasePath) && !string.IsNullOrEmpty(endpointGuid))
            {
                SaveChildApoClsid(childApoHive, childAposBasePath, endpointGuid, wrappedChild, PkeyFxPreMix);
                fxKey.SetValue(PkeyFxPreMix, ApoClsid, RegistryValueKind.String);
                CleanupOrphanedStreamingModes(fxKey);
                string childName = ResolveApoFriendlyName(childApoHive, wrappedChild);
                installedMode = string.Format("LFX — цепочка после {0}", childName);
                return installedMode;
            }

            // Not using LFX child-wrapping: preserve any previously wrapped child APO back into ,1 before deleting ChildApos
            if (!string.IsNullOrWhiteSpace(wrappedChild) && string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxPreMix) as string))
            {
                fxKey.SetValue(PkeyFxPreMix, wrappedChild, RegistryValueKind.String);
            }
            DeleteChildApoEntry(childApoHive, childAposBasePath, endpointGuid);

            bool hasOtherLfx = !string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxPreMix) as string);

            if (hookMode == ApoHookMode.LegacyLfx)
            {
                if (hasOtherLfx || hasOtherSfx || hasOtherEfx)
                {
                    AppendClsidToMultiString(fxKey, PkeyCompositeFxEndpoint, PkeyFxEndpointEffect, ApoClsid);
                    EnsureStreamingModes(fxKey, PkeyEfxStreamingModes);
                    CleanupOrphanedStreamingModes(fxKey);
                    hasLegacyLfxWarning = hasOtherLfx && !hasOtherSfx && !hasOtherEfx;
                    installedMode = "Composite EFX (после других APO)";
                }
                else
                {
                    fxKey.SetValue(PkeyFxPreMix, ApoClsid, RegistryValueKind.String);
                    CleanupOrphanedStreamingModes(fxKey);
                    installedMode = "LFX (PreMix)";
                }
            }
            else if (hookMode == ApoHookMode.StreamSfx)
            {
                if (hasOtherSfx)
                {
                    AppendClsidToMultiString(fxKey, PkeyCompositeFxStream, PkeyFxStreamEffect, ApoClsid);
                    installedMode = "Composite SFX (после других APO)";
                }
                else
                {
                    fxKey.SetValue(PkeyFxStreamEffect, ApoClsid, RegistryValueKind.String);
                    installedMode = "SFX (Stream Effect)";
                }
                EnsureStreamingModes(fxKey, PkeySfxStreamingModes);
                CleanupOrphanedStreamingModes(fxKey);
                hasLegacyLfxWarning = hasOtherLfx && !hasOtherSfx && !hasOtherEfx;
            }
            else
            {
                bool useComposite = (hookMode == ApoHookMode.CompositeEndpointEfx) || hasOtherEfx;
                if (useComposite)
                {
                    AppendClsidToMultiString(fxKey, PkeyCompositeFxEndpoint, PkeyFxEndpointEffect, ApoClsid);
                    installedMode = hasOtherEfx ? "Composite EFX (после других APO)" : "Composite EFX";
                }
                else
                {
                    fxKey.DeleteValue(PkeyCompositeFxEndpoint, false);
                    fxKey.SetValue(PkeyFxEndpointEffect, ApoClsid, RegistryValueKind.String);
                    installedMode = "EFX (Endpoint Effect)";
                }
                EnsureStreamingModes(fxKey, PkeyEfxStreamingModes);
                CleanupOrphanedStreamingModes(fxKey);
                hasLegacyLfxWarning = hasOtherLfx && !hasOtherSfx && !hasOtherEfx;
            }

            return installedMode;
        }

        private static void SaveChildApoClsid(RegistryKey root, string childAposBasePath, string endpointGuid, string childClsid, string originalSlot)
        {
            if (root == null || string.IsNullOrEmpty(childAposBasePath) || string.IsNullOrEmpty(endpointGuid)) return;
            using (RegistryKey k = root.CreateSubKey(childAposBasePath + @"\" + endpointGuid, RegistryKeyPermissionCheck.ReadWriteSubTree))
            {
                if (k != null)
                {
                    k.SetValue("ChildClsid", childClsid, RegistryValueKind.String);
                    k.SetValue("OriginalSlot", originalSlot ?? PkeyFxPreMix, RegistryValueKind.String);
                }
            }
        }

        private static void DeleteChildApoEntry(RegistryKey root, string childAposBasePath, string endpointGuid)
        {
            if (root == null || string.IsNullOrEmpty(childAposBasePath) || string.IsNullOrEmpty(endpointGuid)) return;
            try
            {
                using (RegistryKey parent = root.OpenSubKey(childAposBasePath, true))
                {
                    if (parent != null)
                    {
                        parent.DeleteSubKeyTree(endpointGuid, false);
                    }
                }
            }
            catch { }
        }

        private static void ClearCircularEqualizerApoPreMixChild(RegistryKey hklm, string endpointGuid)
        {
            if (hklm == null || string.IsNullOrEmpty(endpointGuid)) return;
            try
            {
                using (RegistryKey eqKey = hklm.OpenSubKey(@"SOFTWARE\EqualizerAPO\Child APOs\" + endpointGuid, true))
                {
                    if (eqKey != null)
                    {
                        string preMixChild = eqKey.GetValue("PreMixChild") as string;
                        if (string.Equals(preMixChild, ApoClsid, StringComparison.OrdinalIgnoreCase))
                        {
                            eqKey.SetValue("PreMixChild", string.Empty, RegistryValueKind.String);
                        }
                    }
                }
            }
            catch { }
        }

        private static string[] GetNonEmptyMultiString(RegistryKey fxKey, string valueName)
        {
            string[] arr = fxKey.GetValue(valueName) as string[];
            if (arr == null || arr.Length == 0)
            {
                return new string[0];
            }
            return arr.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        }

        private static bool HasAnyApoInSlots(RegistryKey fxKey)
        {
            if (!string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxPreMix) as string)) return true;
            if (!string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxStreamEffect) as string)) return true;
            if (!string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxModeEffect) as string)) return true;
            if (!string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxEndpointEffect) as string)) return true;
            if (GetNonEmptyMultiString(fxKey, PkeyCompositeFxStream).Length > 0) return true;
            if (GetNonEmptyMultiString(fxKey, PkeyCompositeFxMode).Length > 0) return true;
            if (GetNonEmptyMultiString(fxKey, PkeyCompositeFxEndpoint).Length > 0) return true;
            return false;
        }

        private static void RemoveOurClsidFromAllSlots(RegistryKey fxKey)
        {
            string[] singleSlots = new[] { PkeyFxPreMix, PkeyFxStreamEffect, PkeyFxModeEffect, PkeyFxEndpointEffect };
            foreach (string slot in singleSlots)
            {
                string val = fxKey.GetValue(slot) as string;
                if (string.Equals(val, ApoClsid, StringComparison.OrdinalIgnoreCase))
                {
                    fxKey.DeleteValue(slot, false);
                }
            }
            string[] multiSlots = new[] { PkeyCompositeFxStream, PkeyCompositeFxMode, PkeyCompositeFxEndpoint };
            foreach (string slot in multiSlots)
            {
                string[] arr = fxKey.GetValue(slot) as string[];
                if (arr != null)
                {
                    string[] filtered = arr.Where(s => !string.IsNullOrWhiteSpace(s) && !string.Equals(s, ApoClsid, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (filtered.Length == 0)
                    {
                        fxKey.DeleteValue(slot, false);
                    }
                    else
                    {
                        fxKey.SetValue(slot, filtered, RegistryValueKind.MultiString);
                    }
                }
            }
        }

        private static void AppendClsidToMultiString(RegistryKey fxKey, string compositeKey, string singleKey, string clsid)
        {
            var list = new List<string>();
            string[] existingComp = fxKey.GetValue(compositeKey) as string[];
            if (existingComp != null)
            {
                list.AddRange(existingComp.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            string existingSingle = fxKey.GetValue(singleKey) as string;
            if (!string.IsNullOrWhiteSpace(existingSingle))
            {
                if (!list.Any(s => string.Equals(s, existingSingle, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(existingSingle);
                }
                fxKey.DeleteValue(singleKey, false);
            }
            if (!list.Any(s => string.Equals(s, clsid, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(clsid);
            }
            fxKey.SetValue(compositeKey, list.ToArray(), RegistryValueKind.MultiString);
        }

        private static void EnsureStreamingModes(RegistryKey fxKey, string modesKey)
        {
            var modes = new List<string>();
            string[] existingModes = fxKey.GetValue(modesKey) as string[];
            if (existingModes != null)
            {
                modes.AddRange(existingModes.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            foreach (string m in SupportedStreamingModes)
            {
                if (!modes.Any(x => string.Equals(x, m, StringComparison.OrdinalIgnoreCase)))
                {
                    modes.Add(m);
                }
            }
            fxKey.SetValue(modesKey, modes.ToArray(), RegistryValueKind.MultiString);
        }

        private static void CleanupOrphanedStreamingModes(RegistryKey fxKey)
        {
            if (fxKey.GetValue(PkeyFxStreamEffect) == null && fxKey.GetValue(PkeyCompositeFxStream) == null)
            {
                fxKey.DeleteValue(PkeySfxStreamingModes, false);
            }
            if (fxKey.GetValue(PkeyFxEndpointEffect) == null && fxKey.GetValue(PkeyCompositeFxEndpoint) == null)
            {
                fxKey.DeleteValue(PkeyEfxStreamingModes, false);
            }
        }

        public static ApoOperationResult UninstallFromMicrophoneElevated(string wasapiDeviceId)
        {
            try
            {
                if (!IsProcessElevated())
                {
                    return new ApoOperationResult { Success = false, Message = "Для удаления APO требуются права администратора." };
                }

                string endpointGuid = ExtractEndpointGuid(wasapiDeviceId);
                if (string.IsNullOrEmpty(endpointGuid))
                {
                    return new ApoOperationResult { Success = false, Message = "Не удалось определить GUID выбранного микрофона." };
                }

                string fxSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture\" + endpointGuid + @"\FxProperties";
                TakeRegistryKeyOwnershipAndGrantAdmins(fxSubKey);

                TryStopAudioService();
                bool needRestartAudio = true;

                try
                {
                    string backupPath = GetBackupPath(endpointGuid);
                    bool preservedOtherApos = false;
                    using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    using (RegistryKey fxKey = hklm.OpenSubKey(fxSubKey, RegistryKeyPermissionCheck.ReadWriteSubTree))
                    {
                        if (fxKey != null)
                        {
                            preservedOtherApos = ApplyUninstallToFxKey(fxKey, backupPath, hklm, ChildAposRegSubKey, endpointGuid);
                        }
                    }

                    TryStartAudioService();
                    needRestartAudio = false;

                    return new ApoOperationResult
                    {
                        Success = true,
                        Message = preservedOtherApos
                            ? "SoundDeck APO удалён с микрофона. Другие установленные APO сохранены без изменений, служба Windows Audio перезапущена."
                            : "SoundDeck APO удалён с микрофона, исходные настройки восстановлены и служба Windows Audio перезапущена."
                    };
                }
                finally
                {
                    if (needRestartAudio)
                    {
                        TryStartAudioService();
                    }
                }
            }
            catch (Exception ex)
            {
                TryStartAudioService();
                return new ApoOperationResult { Success = false, Message = "Ошибка удаления APO: " + ex.Message };
            }
        }

        internal static bool ApplyUninstallToFxKey(
            RegistryKey fxKey,
            string backupPath,
            RegistryKey childApoHive = null,
            string childAposBasePath = null,
            string endpointGuid = null)
        {
            string wrappedChild = ReadChildApoClsid(childApoHive, childAposBasePath, endpointGuid);

            // First remove only SoundDeck's own CLSID from every slot
            RemoveOurClsidFromAllSlots(fxKey);

            // If SoundDeck was wrapping a Child APO in LFX (,1), restore that Child APO directly back into ,1!
            if (!string.IsNullOrWhiteSpace(wrappedChild))
            {
                DeleteChildApoEntry(childApoHive, childAposBasePath, endpointGuid);
                if (string.IsNullOrWhiteSpace(fxKey.GetValue(PkeyFxPreMix) as string))
                {
                    fxKey.SetValue(PkeyFxPreMix, wrappedChild, RegistryValueKind.String);
                }
                CleanupOrphanedStreamingModes(fxKey);
                if (string.Equals(fxKey.GetValue(PkeyFxTitle) as string, "SoundDeck APO", StringComparison.OrdinalIgnoreCase))
                {
                    fxKey.DeleteValue(PkeyFxTitle, false);
                }
                if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
                {
                    try { File.Delete(backupPath); } catch { }
                }
                return true;
            }

            DeleteChildApoEntry(childApoHive, childAposBasePath, endpointGuid);

            // If any other APO (Equalizer APO, Realtek, NVIDIA, etc.) is present — whether installed
            // before OR after SoundDeck — do a surgical cleanup instead of overwriting FxProperties with an old backup!
            if (HasAnyApoInSlots(fxKey))
            {
                FxPropertiesBackupDocument backupDoc = null;
                if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
                {
                    try
                    {
                        backupDoc = JsonHelper.Deserialize<FxPropertiesBackupDocument>(File.ReadAllText(backupPath, Encoding.UTF8));
                    }
                    catch
                    {
                    }
                }

                // If we promoted a single-slot APO into a composite multi-string during install, demote it cleanly back
                DemoteSingleSlotIfBackedUp(fxKey, PkeyCompositeFxEndpoint, PkeyFxEndpointEffect, backupDoc);
                DemoteSingleSlotIfBackedUp(fxKey, PkeyCompositeFxStream, PkeyFxStreamEffect, backupDoc);

                CleanupOrphanedStreamingModes(fxKey);
                if (string.Equals(fxKey.GetValue(PkeyFxTitle) as string, "SoundDeck APO", StringComparison.OrdinalIgnoreCase))
                {
                    fxKey.DeleteValue(PkeyFxTitle, false);
                }
                if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
                {
                    try { File.Delete(backupPath); } catch { }
                }
                return true;
            }

            // No other APOs remain: full restore from backup (if available) or clean removal of our metadata
            if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
            {
                RestoreBackup(backupPath, fxKey);
                try { File.Delete(backupPath); } catch { }
            }
            else
            {
                CleanupOrphanedStreamingModes(fxKey);
                if (string.Equals(fxKey.GetValue(PkeyFxTitle) as string, "SoundDeck APO", StringComparison.OrdinalIgnoreCase))
                {
                    fxKey.DeleteValue(PkeyFxTitle, false);
                }
            }
            return false;
        }

        private static void DemoteSingleSlotIfBackedUp(RegistryKey fxKey, string compositeKey, string singleKey, FxPropertiesBackupDocument backupDoc)
        {
            if (backupDoc == null || backupDoc.Properties == null)
            {
                return;
            }
            if (!string.IsNullOrWhiteSpace(fxKey.GetValue(singleKey) as string))
            {
                return;
            }
            string[] remaining = GetNonEmptyMultiString(fxKey, compositeKey);
            if (remaining.Length != 1)
            {
                return;
            }

            bool backupHadComposite = backupDoc.Properties.Any(p => p != null && string.Equals(p.Name, compositeKey, StringComparison.OrdinalIgnoreCase));
            FxPropertyBackupItem backupSingle = backupDoc.Properties.FirstOrDefault(p => p != null && string.Equals(p.Name, singleKey, StringComparison.OrdinalIgnoreCase));
            if (!backupHadComposite && backupSingle != null && string.Equals(backupSingle.StringValue, remaining[0], StringComparison.OrdinalIgnoreCase))
            {
                fxKey.DeleteValue(compositeKey, false);
                fxKey.SetValue(singleKey, remaining[0], RegistryValueKind.String);
            }
        }

        private static void RegisterComAndApoMetadata(string dllPath)
        {
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                using (RegistryKey clsidKey = hklm.CreateSubKey(@"SOFTWARE\Classes\CLSID\" + ApoClsid))
                {
                    clsidKey.SetValue(null, "SoundDeck Capture Mixer APO", RegistryValueKind.String);
                    using (RegistryKey inproc = clsidKey.CreateSubKey("InprocServer32"))
                    {
                        inproc.SetValue(null, dllPath, RegistryValueKind.String);
                        inproc.SetValue("ThreadingModel", "Both", RegistryValueKind.String);
                    }
                }

                using (RegistryKey apoKey = hklm.CreateSubKey(@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\" + ApoClsid))
                {
                    apoKey.SetValue("FriendlyName", "SoundDeck Capture Mixer APO", RegistryValueKind.String);
                    apoKey.SetValue("Copyright", "Copyright (C) 2026 SoundDeck", RegistryValueKind.String);
                    apoKey.SetValue("MajorVersion", 1, RegistryValueKind.DWord);
                    apoKey.SetValue("MinorVersion", 0, RegistryValueKind.DWord);
                    apoKey.SetValue("Flags", 15, RegistryValueKind.DWord); // APO_FLAG_DEFAULT | APO_FLAG_INPLACE
                    apoKey.SetValue("MinInputConnections", 1, RegistryValueKind.DWord);
                    apoKey.SetValue("MaxInputConnections", 1, RegistryValueKind.DWord);
                    apoKey.SetValue("MinOutputConnections", 1, RegistryValueKind.DWord);
                    apoKey.SetValue("MaxOutputConnections", 1, RegistryValueKind.DWord);
                    apoKey.SetValue("MaxInstances", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
                    string[] interfaces = new[]
                    {
                        ApoInterface0,                               // IAudioProcessingObject
                        "{9E1D6A6D-DDBC-4E95-A4C7-AD64BA37846C}",    // IAudioProcessingObjectRT
                        "{0E5ED805-ABA6-49C3-8F9A-2B8C889C4FA8}",    // IAudioProcessingObjectConfiguration
                        "{5FA00F27-ADD6-499A-8A9D-6B98521FA75B}",    // IAudioSystemEffects
                        "{BAFE99D2-7436-44CE-9E0E-4D89AFBFFF56}"     // IAudioSystemEffects2
                    };
                    apoKey.SetValue("NumAPOInterfaces", interfaces.Length, RegistryValueKind.DWord);
                    for (int i = 0; i < interfaces.Length; i++)
                    {
                        apoKey.SetValue("APOInterface" + i, interfaces[i], RegistryValueKind.String);
                    }
                }

                // Allow unsigned third-party APO loading in audiodg.exe on Windows 10/11 (same as Equalizer APO)
                using (RegistryKey audioKey = hklm.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Audio"))
                {
                    if (audioKey != null)
                    {
                        audioKey.SetValue("DisableProtectedAudioDG", 1, RegistryValueKind.DWord);
                    }
                }
            }
        }

        private static string GetBackupPath(string endpointGuid)
        {
            string safe = endpointGuid.Trim('{', '}');
            return Path.Combine(BackupDirectory, safe + ".json");
        }

        private static void SaveBackupIfMissing(string endpointGuid, RegistryKey fxKey)
        {
            string path = GetBackupPath(endpointGuid);
            if (File.Exists(path))
            {
                return;
            }
            SaveBackupToPath(endpointGuid, fxKey, path);
        }

        internal static void SaveBackupToPath(string endpointGuid, RegistryKey fxKey, string path)
        {
            var doc = new FxPropertiesBackupDocument
            {
                EndpointGuid = endpointGuid,
                CreatedUtc = DateTime.UtcNow.ToString("o"),
                ExistedBefore = true
            };

            foreach (string name in fxKey.GetValueNames())
            {
                object val = fxKey.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                RegistryValueKind kind = fxKey.GetValueKind(name);
                var item = new FxPropertyBackupItem { Name = name, Kind = kind.ToString() };
                if (kind == RegistryValueKind.String || kind == RegistryValueKind.ExpandString)
                {
                    item.StringValue = val as string;
                }
                else if (kind == RegistryValueKind.MultiString)
                {
                    var arr = val as string[];
                    item.MultiStringValue = arr != null ? new List<string>(arr) : new List<string>();
                }
                else if (kind == RegistryValueKind.DWord && val is int)
                {
                    item.DwordValue = (int)val;
                }
                else if (kind == RegistryValueKind.Binary && val is byte[])
                {
                    item.BinaryBase64 = Convert.ToBase64String((byte[])val);
                }
                doc.Properties.Add(item);
            }

            File.WriteAllText(path, JsonHelper.Serialize(doc), Encoding.UTF8);
        }

        private static void RestoreBackup(string backupPath, RegistryKey fxKey)
        {
            string json = File.ReadAllText(backupPath, Encoding.UTF8);
            var doc = JsonHelper.Deserialize<FxPropertiesBackupDocument>(json);
            if (doc == null)
            {
                return;
            }

            // Delete values we may have added
            string[] managedKeys = new[]
            {
                PkeyFxAssociation, PkeyFxTitle, PkeyFxPreMix, PkeyFxStreamEffect, PkeyFxEndpointEffect,
                PkeyCompositeFxStream, PkeyCompositeFxEndpoint, PkeySfxStreamingModes, PkeyEfxStreamingModes, PkeyDisableSysFx
            };
            foreach (string mk in managedKeys)
            {
                fxKey.DeleteValue(mk, false);
            }

            if (doc.Properties != null)
            {
                foreach (FxPropertyBackupItem item in doc.Properties)
                {
                    if (item == null || item.Name == null) continue;
                    RegistryValueKind kind;
                    if (!Enum.TryParse(item.Kind, out kind)) continue;
                    if (kind == RegistryValueKind.String || kind == RegistryValueKind.ExpandString)
                    {
                        fxKey.SetValue(item.Name, item.StringValue ?? string.Empty, kind);
                    }
                    else if (kind == RegistryValueKind.MultiString)
                    {
                        fxKey.SetValue(item.Name, item.MultiStringValue != null ? item.MultiStringValue.ToArray() : new string[0], kind);
                    }
                    else if (kind == RegistryValueKind.DWord)
                    {
                        fxKey.SetValue(item.Name, item.DwordValue, kind);
                    }
                    else if (kind == RegistryValueKind.Binary && !string.IsNullOrEmpty(item.BinaryBase64))
                    {
                        fxKey.SetValue(item.Name, Convert.FromBase64String(item.BinaryBase64), kind);
                    }
                }
            }
        }

        private static string ResolveApoFriendlyName(RegistryKey hklm, string clsid)
        {
            try
            {
                using (RegistryKey apo = hklm.OpenSubKey(@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\" + clsid))
                {
                    if (apo != null)
                    {
                        string name = apo.GetValue("FriendlyName") as string;
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            return name;
                        }
                    }
                }
            }
            catch
            {
            }
            return clsid;
        }

        private static void CopyFileWithRetry(string sourcePath, string destPath)
        {
            Exception lastEx = null;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                try
                {
                    File.Copy(sourcePath, destPath, true);
                    return;
                }
                catch (IOException ex)
                {
                    lastEx = ex;
                    System.Threading.Thread.Sleep(250);
                }
                catch (UnauthorizedAccessException ex)
                {
                    lastEx = ex;
                    System.Threading.Thread.Sleep(250);
                }
            }
            if (lastEx != null)
            {
                throw lastEx;
            }
        }

        private static void GrantAudioEngineReadAccess(string path)
        {
            try
            {
                EnablePrivilege("SeTakeOwnershipPrivilege");
                EnablePrivilege("SeRestorePrivilege");

                var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var readSids = new[]
                {
                    new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
                    new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                    new SecurityIdentifier("S-1-15-2-1") // ALL APPLICATION PACKAGES
                };

                if (Directory.Exists(path))
                {
                    var ds = new DirectorySecurity();
                    ds.SetOwner(adminsSid);
                    ds.SetAccessRuleProtection(true, false);
                    ds.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                    ds.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                    foreach (SecurityIdentifier sid in readSids)
                    {
                        ds.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute,
                            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                    }
                    Directory.SetAccessControl(path, ds);
                }
                else if (File.Exists(path))
                {
                    var fs = new FileSecurity();
                    fs.SetOwner(adminsSid);
                    fs.SetAccessRuleProtection(true, false);
                    fs.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
                    fs.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, AccessControlType.Allow));
                    foreach (SecurityIdentifier sid in readSids)
                    {
                        fs.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
                    }
                    File.SetAccessControl(path, fs);
                }
            }
            catch
            {
            }
        }

        private static void TakeRegistryKeyOwnershipAndGrantAdmins(string subKeyPath)
        {
            EnablePrivilege("SeTakeOwnershipPrivilege");
            EnablePrivilege("SeRestorePrivilege");
            EnablePrivilege("SeBackupPrivilege");

            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            // Ensure parent endpoint key also allows opening FxProperties if needed
            string parentPath = subKeyPath.EndsWith(@"\FxProperties", StringComparison.OrdinalIgnoreCase)
                ? subKeyPath.Substring(0, subKeyPath.Length - @"\FxProperties".Length)
                : null;

            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                if (!string.IsNullOrEmpty(parentPath))
                {
                    TakeSingleKeyOwnership(hklm, parentPath, adminsSid);
                }
                TakeSingleKeyOwnership(hklm, subKeyPath, adminsSid);
            }
        }

        private static void TakeSingleKeyOwnership(RegistryKey hklm, string path, SecurityIdentifier adminsSid)
        {
            try
            {
                using (RegistryKey key = hklm.OpenSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.TakeOwnership))
                {
                    if (key == null) return;
                    RegistrySecurity sec = key.GetAccessControl(AccessControlSections.None);
                    sec.SetOwner(adminsSid);
                    key.SetAccessControl(sec);
                }
            }
            catch
            {
            }

            try
            {
                using (RegistryKey key = hklm.OpenSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
                {
                    if (key == null) return;
                    RegistrySecurity sec = key.GetAccessControl(AccessControlSections.Access);
                    sec.AddAccessRule(new RegistryAccessRule(
                        adminsSid,
                        RegistryRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                    key.SetAccessControl(sec);
                }
            }
            catch
            {
            }
        }

        private static bool TryStopAudioService()
        {
            try
            {
                using (var sc = new ServiceController("Audiosrv"))
                {
                    if (sc.Status == ServiceControllerStatus.Stopped)
                    {
                        return true;
                    }
                    if (sc.Status != ServiceControllerStatus.StopPending)
                    {
                        sc.Stop();
                    }
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(12));
                    return sc.Status == ServiceControllerStatus.Stopped;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void TryStartAudioService()
        {
            try
            {
                using (var builder = new ServiceController("AudioEndpointBuilder"))
                {
                    if (builder.Status == ServiceControllerStatus.Stopped)
                    {
                        builder.Start();
                        builder.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                    }
                }
            }
            catch { }

            try
            {
                using (var sc = new ServiceController("Audiosrv"))
                {
                    if (sc.Status != ServiceControllerStatus.Running)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(12));
                    }
                }
            }
            catch { }
        }

        private static void EnablePrivilege(string privilegeName)
        {
            IntPtr hToken;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out hToken))
            {
                return;
            }
            try
            {
                LUID luid;
                if (LookupPrivilegeValue(null, privilegeName, out luid))
                {
                    var tp = new TOKEN_PRIVILEGES
                    {
                        PrivilegeCount = 1,
                        Luid = luid,
                        Attributes = SE_PRIVILEGE_ENABLED
                    };
                    AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
            finally
            {
                CloseHandle(hToken);
            }
        }

        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);
    }
}
