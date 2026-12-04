using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace WinIfList
{
    public static class NetworkActions
    {
        public static bool RestartAsAdministrator(out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Application.ExecutablePath;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process.Start(psi);
                return true;
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223)
                {
                    errorMessage = "管理者権限への昇格がユーザーによってキャンセルされました。";
                }
                else
                {
                    errorMessage = string.Format("管理者として再起動できませんでした: {0}", ex.Message);
                }
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = string.Format("管理者として再起動できませんでした: {0}", ex.Message);
                return false;
            }
        }

        public static void RunIpconfigRenewAsync(
            string adapterName,
            bool releaseFirst,
            Action<string> onLog,
            Action<bool, string> onCompleted)
        {
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    if (string.IsNullOrEmpty(adapterName))
                    {
                        if (onCompleted != null)
                        {
                            onCompleted(false, "対象インターフェース名が空です。");
                        }
                        return;
                    }

                    string safeName = adapterName.Replace("\"", string.Empty);
                    bool allOk = true;

                    if (releaseFirst)
                    {
                        string relArgs = string.Format("/release \"{0}\"", safeName);
                        if (onLog != null)
                        {
                            onLog(string.Format("> ipconfig.exe {0}", relArgs));
                        }
                        int relCode;
                        string relOut = ExecuteIpconfig(relArgs, out relCode);
                        if (onLog != null && !string.IsNullOrEmpty(relOut))
                        {
                            onLog(relOut.TrimEnd());
                        }
                        if (relCode != 0)
                        {
                            allOk = false;
                        }
                    }

                    string renArgs = string.Format("/renew \"{0}\"", safeName);
                    if (onLog != null)
                    {
                        onLog(string.Format("> ipconfig.exe {0}", renArgs));
                    }
                    int renCode;
                    string renOut = ExecuteIpconfig(renArgs, out renCode);
                    if (onLog != null && !string.IsNullOrEmpty(renOut))
                    {
                        onLog(renOut.TrimEnd());
                    }

                    if (renCode != 0)
                    {
                        allOk = false;
                    }

                    string summary = allOk
                        ? string.Format("'{0}' の DHCP 更新が完了しました。", adapterName)
                        : string.Format("'{0}' の DHCP 更新でエラーが発生しました (終了コード: {1})。", adapterName, renCode);

                    if (onCompleted != null)
                    {
                        onCompleted(allOk, summary);
                    }
                }
                catch (Exception ex)
                {
                    if (onCompleted != null)
                    {
                        onCompleted(false, string.Format("ipconfig 実行中に例外が発生しました: {0}", ex.Message));
                    }
                }
            });
        }

        private static string ExecuteIpconfig(string arguments, out int exitCode)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = "ipconfig.exe";
            psi.Arguments = arguments;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            psi.StandardOutputEncoding = Encoding.Default;
            psi.StandardErrorEncoding = Encoding.Default;

            using (Process proc = Process.Start(psi))
            {
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(30000);
                exitCode = proc.HasExited ? proc.ExitCode : -1;

                StringBuilder sb = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(stdout))
                {
                    sb.AppendLine(stdout.Trim());
                }
                if (!string.IsNullOrWhiteSpace(stderr))
                {
                    sb.AppendLine("[stderr] " + stderr.Trim());
                }
                return sb.ToString();
            }
        }

        public static bool OpenAdapterProperties(string adapterName, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (string.IsNullOrEmpty(adapterName))
            {
                errorMessage = "インターフェース名が指定されていません。";
                return false;
            }

            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null)
                {
                    errorMessage = "Shell.Application COM コンポーネントが見つかりません。";
                    return false;
                }

                object shell = Activator.CreateInstance(shellType);
                object folder = shellType.InvokeMember(
                    "NameSpace",
                    BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { "::{7007ACC7-3202-11D1-AAD2-00805FC1270E}" });

                if (folder == null)
                {
                    errorMessage = "コントロールパネルのネットワーク接続フォルダを開けませんでした。";
                    return false;
                }

                object items = folder.GetType().InvokeMember(
                    "Items",
                    BindingFlags.InvokeMethod,
                    null,
                    folder,
                    null);

                int count = Convert.ToInt32(items.GetType().InvokeMember(
                    "Count",
                    BindingFlags.GetProperty,
                    null,
                    items,
                    null));

                object matchedItem = null;
                for (int i = 0; i < count; i++)
                {
                    object item = items.GetType().InvokeMember(
                        "Item",
                        BindingFlags.InvokeMethod,
                        null,
                        items,
                        new object[] { i });

                    if (item == null)
                    {
                        continue;
                    }

                    object nameObj = item.GetType().InvokeMember(
                        "Name",
                        BindingFlags.GetProperty,
                        null,
                        item,
                        null);

                    string itemName = nameObj != null ? nameObj.ToString() : string.Empty;
                    if (string.Equals(itemName, adapterName, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedItem = item;
                        break;
                    }
                }

                if (matchedItem == null)
                {
                    errorMessage = string.Format(
                        "ネットワーク接続フォルダ内に '{0}' が見つかりませんでした（未装着・Loopback・Tunnel 等は対象外です）。",
                        adapterName);
                    return false;
                }

                object verbs = matchedItem.GetType().InvokeMember(
                    "Verbs",
                    BindingFlags.InvokeMethod,
                    null,
                    matchedItem,
                    null);

                int verbCount = Convert.ToInt32(verbs.GetType().InvokeMember(
                    "Count",
                    BindingFlags.GetProperty,
                    null,
                    verbs,
                    null));

                object propertiesVerb = null;
                for (int i = 0; i < verbCount; i++)
                {
                    object verb = verbs.GetType().InvokeMember(
                        "Item",
                        BindingFlags.InvokeMethod,
                        null,
                        verbs,
                        new object[] { i });

                    if (verb == null)
                    {
                        continue;
                    }

                    object vNameObj = verb.GetType().InvokeMember(
                        "Name",
                        BindingFlags.GetProperty,
                        null,
                        verb,
                        null);

                    string rawName = vNameObj != null ? vNameObj.ToString() : string.Empty;
                    string cleanName = rawName.Replace("&", string.Empty).Trim();

                    if (string.Equals(cleanName, "Properties", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cleanName, "プロパティ", StringComparison.OrdinalIgnoreCase))
                    {
                        propertiesVerb = verb;
                        break;
                    }
                }

                if (propertiesVerb != null)
                {
                    propertiesVerb.GetType().InvokeMember(
                        "DoIt",
                        BindingFlags.InvokeMethod,
                        null,
                        propertiesVerb,
                        null);
                    return true;
                }

                matchedItem.GetType().InvokeMember(
                    "InvokeVerb",
                    BindingFlags.InvokeMethod,
                    null,
                    matchedItem,
                    new object[] { "properties" });
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = string.Format("プロパティ画面の起動に失敗しました: {0}", ex.Message);
                return false;
            }
        }

        public static bool OpenNetworkConnectionsControlPanel(out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "control.exe";
                psi.Arguments = "ncpa.cpl";
                psi.UseShellExecute = true;
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = string.Format("ネットワーク接続 (ncpa.cpl) の起動に失敗しました: {0}", ex.Message);
                return false;
            }
        }
    }
}
