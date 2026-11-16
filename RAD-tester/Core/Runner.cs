// Runner.cs - テスト実行エンジン (名前解決 → 接続 → 要求/応答 → 検証)

using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RadiusTest
{
    // ------------------------------------------------------------------
    // テスト実行エンジン (Runner)
    // ------------------------------------------------------------------
    public static class Runner
    {
        public static Options O = new Options();

        // 相互認証検証用の MS-CHAPv2 セッション状態
        private static byte[]? _lastMsAuthChallenge;
        private static byte[]? _lastMsPeerChallenge;
        private static byte[]? _lastMsNtResponse;

        // ローカル IP 検索結果のキャッシュ (EAP 往復ごとの NetworkInterface 再走査を防止)
        private static IPAddress? _cachedLocalIpv4;
        private static bool _localIpv4Searched;
        private static IPAddress? _cachedLocalIpv6;
        private static bool _localIpv6Searched;

        private static void ResetLocalIpCache()
        {
            _cachedLocalIpv4 = null;
            _localIpv4Searched = false;
            _cachedLocalIpv6 = null;
            _localIpv6Searched = false;
        }

        public static void AddExtra(RadiusPacket p, string spec, bool isHex)
        {
            int eq = spec.IndexOf('=');
            if (eq <= 0) throw new ArgumentException($"属性の指定形式が正しくありません: '{spec}' (name=value 形式で指定してください)");
            string key = spec.Substring(0, eq).Trim();
            string val = spec.Substring(eq + 1);

            byte? type = Dict.Lookup(key);
            if (!type.HasValue) throw new ArgumentException($"未定義の属性名または番号です: '{key}'");

            byte[] bytes;
            if (isHex)
            {
                string clean = val.Replace(" ", "").Replace("0x", "");
                if (clean.Length % 2 != 0) throw new ArgumentException($"16進数値 '{val}' の桁数は偶数である必要があります。");
                try
                {
                    bytes = Convert.FromHexString(clean);
                }
                catch (FormatException ex)
                {
                    throw new ArgumentException($"無効な 16 進数文字列です: '{val}' ({ex.Message})");
                }
            }
            else
            {
                if (IPAddress.TryParse(val, out var ip))
                {
                    bytes = ip.GetAddressBytes();
                }
                else if (uint.TryParse(val, out uint n))
                {
                    p.Attrs.Add(RadiusAttr.FromUInt32(type.Value, n));
                    return;
                }
                else
                {
                    bytes = Encoding.UTF8.GetBytes(val);
                }
            }
            p.Attrs.Add(new RadiusAttr(type.Value, bytes));
        }

        /// <summary>
        /// 有効なネットワークインターフェースから指定されたファミリの非ループバック IP を検索します（実行中はキャッシュを利用）。
        /// </summary>
        public static IPAddress? FindLocalIp(AddressFamily family)
        {
            if (family == AddressFamily.InterNetwork && _localIpv4Searched) return _cachedLocalIpv4;
            if (family == AddressFamily.InterNetworkV6 && _localIpv6Searched) return _cachedLocalIpv6;

            IPAddress? found = null;
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    foreach (var ip in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ip.Address.AddressFamily == family && !IPAddress.IsLoopback(ip.Address))
                        {
                            if (family == AddressFamily.InterNetworkV6 && ip.Address.IsIPv6LinkLocal) continue;
                            found = ip.Address;
                            break;
                        }
                    }
                    if (found != null) break;
                }
            }
            catch { }

            if (family == AddressFamily.InterNetwork)
            {
                _cachedLocalIpv4 = found;
                _localIpv4Searched = true;
            }
            else if (family == AddressFamily.InterNetworkV6)
            {
                _cachedLocalIpv6 = found;
                _localIpv6Searched = true;
            }
            return found;
        }

        /// <summary>
        /// NAS IP 属性 (NAS-IP-Address: Type 4 / NAS-IPv6-Address: Type 95) を追加します。
        /// - IPv4 接続時: NAS-IP-Address を自動設定 (未指定時)。NAS-IPv6-Address は明示指定がなければ送信しない。
        /// - IPv6 接続時: NAS-IPv6-Address を自動設定 (未指定時)。NAS-IP-Address は明示指定がなければ送信しない。
        /// - 両方指定された場合、または接続種別と異なるプロトコルが指定された場合は両方送信されます (RFC 3162)。
        /// - "none" が指定された場合は該当属性の送信を抑止します。
        /// </summary>
        public static void AddNasIpAttr(RadiusPacket req, string? nasIpStr, string? nasIpv6Str, IPAddress? autoLocalIp = null)
        {
            // nasIpStr にカンマ等で IPv6 が含まれている場合の互換処理
            if (!string.IsNullOrWhiteSpace(nasIpStr) && (nasIpStr.Contains(',') || nasIpStr.Contains(';')))
            {
                var parts = nasIpStr.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                string? v4 = null;
                string? v6 = null;
                foreach (var part in parts)
                {
                    string trimmed = part.Trim();
                    if (IPAddress.TryParse(trimmed, out var ip))
                    {
                        if (ip.AddressFamily == AddressFamily.InterNetwork && v4 == null) v4 = trimmed;
                        else if (ip.AddressFamily == AddressFamily.InterNetworkV6 && v6 == null) v6 = trimmed;
                    }
                }
                if (v4 != null) nasIpStr = v4;
                if (v6 != null && string.IsNullOrWhiteSpace(nasIpv6Str)) nasIpv6Str = v6;
            }
            // nasIpStr 単独に IPv6 アドレスが渡された場合の互換処理
            else if (!string.IsNullOrWhiteSpace(nasIpStr) && string.IsNullOrWhiteSpace(nasIpv6Str))
            {
                string clean = nasIpStr.Trim();
                if (clean.StartsWith('[') && clean.EndsWith(']')) clean = clean[1..^1];
                if (IPAddress.TryParse(clean, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    nasIpv6Str = clean;
                    nasIpStr = null;
                }
            }

            bool isLocalV4 = autoLocalIp?.AddressFamily == AddressFamily.InterNetwork;
            bool isLocalV6 = autoLocalIp?.AddressFamily == AddressFamily.InterNetworkV6;

            // 1. NAS-IP-Address (Type 4: IPv4)
            if (!string.IsNullOrWhiteSpace(nasIpStr))
            {
                if (!nasIpStr.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    if (nasIpStr.Equals("auto", StringComparison.OrdinalIgnoreCase))
                    {
                        var ip = isLocalV4 ? autoLocalIp : FindLocalIp(AddressFamily.InterNetwork);
                        if (ip != null) req.Attrs.Add(new RadiusAttr(RadiusAttrType.NasIpAddress, ip.GetAddressBytes()));
                    }
                    else if (IPAddress.TryParse(nasIpStr, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                    {
                        req.Attrs.Add(new RadiusAttr(RadiusAttrType.NasIpAddress, ip.GetAddressBytes()));
                    }
                }
            }
            else if (isLocalV4)
            {
                req.Attrs.Add(new RadiusAttr(RadiusAttrType.NasIpAddress, autoLocalIp!.GetAddressBytes()));
            }

            // 2. NAS-IPv6-Address (Type 95: IPv6)
            if (!string.IsNullOrWhiteSpace(nasIpv6Str))
            {
                if (!nasIpv6Str.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    if (nasIpv6Str.Equals("auto", StringComparison.OrdinalIgnoreCase))
                    {
                        var ip = isLocalV6 ? autoLocalIp : FindLocalIp(AddressFamily.InterNetworkV6);
                        if (ip != null) req.Attrs.Add(new RadiusAttr(RadiusAttrType.NasIpv6Address, ip.GetAddressBytes()));
                    }
                    else
                    {
                        string clean = nasIpv6Str.Trim();
                        if (clean.StartsWith('[') && clean.EndsWith(']')) clean = clean[1..^1];
                        if (IPAddress.TryParse(clean, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            req.Attrs.Add(new RadiusAttr(RadiusAttrType.NasIpv6Address, ip.GetAddressBytes()));
                        }
                    }
                }
            }
            else if (isLocalV6)
            {
                req.Attrs.Add(new RadiusAttr(RadiusAttrType.NasIpv6Address, autoLocalIp!.GetAddressBytes()));
            }
        }

        /// <summary>
        /// 標準 NAS 属性 (NAS-IP, NAS-Identifier, Calling/Called, NAS-Port-Type/Id, Service-Type, NAS-Port)、
        /// Message-Authenticator (Type 80)、および任意追加属性 (-attr / -attrhex) を一括付与します。
        /// </summary>
        public static void AddStandardNasAndExtraAttrs(RadiusPacket p, Options o, IPAddress? localIp, bool forceMsgAuth = false)
        {
            AddNasIpAttr(p, o.NasIp, o.NasIpv6, localIp);
            if (o.NasId != null) p.Attrs.Add(new RadiusAttr(RadiusAttrType.NasIdentifier, Encoding.UTF8.GetBytes(o.NasId)));
            if (o.Calling != null) p.Attrs.Add(new RadiusAttr(RadiusAttrType.CallingStationId, Encoding.UTF8.GetBytes(o.Calling)));
            if (o.Called != null) p.Attrs.Add(new RadiusAttr(RadiusAttrType.CalledStationId, Encoding.UTF8.GetBytes(o.Called)));
            if (o.NasPortType.HasValue)
            {
                p.Attrs.Add(RadiusAttr.FromUInt32(RadiusAttrType.NasPortType, (uint)o.NasPortType.Value));
            }
            if (o.NasPortId != null) p.Attrs.Add(new RadiusAttr(RadiusAttrType.NasPortId, Encoding.UTF8.GetBytes(o.NasPortId)));
            if (o.ServiceType >= 0)
            {
                p.Attrs.Add(RadiusAttr.FromUInt32(RadiusAttrType.ServiceType, (uint)o.ServiceType));
            }
            if (o.NasPort.HasValue)
            {
                p.Attrs.Add(RadiusAttr.FromUInt32(RadiusAttrType.NasPort, (uint)o.NasPort.Value));
            }

            if (forceMsgAuth || o.MsgAuth) p.Attrs.Add(new RadiusAttr(RadiusAttrType.MessageAuthenticator, new byte[16]));

            foreach (string a in o.Attrs) AddExtra(p, a, false);
            foreach (string a in o.AttrsHex) AddExtra(p, a, true);
        }

        private static RadiusPacket BuildRequest(byte id, byte[] auth, byte[] secret, byte[]? state = null, string? promptResp = null, IPAddress? localIp = null)
        {
            var p = new RadiusPacket
            {
                Code = O.StatusServer ? RadiusCode.StatusServer : RadiusCode.AccessRequest,
                Identifier = id,
                Authenticator = auth
            };

            if (O.StatusServer)
            {
                p.Attrs.Add(new RadiusAttr(RadiusAttrType.MessageAuthenticator, new byte[16]));
                AddNasIpAttr(p, O.NasIp, O.NasIpv6, localIp);
                return p;
            }

            p.Attrs.Add(new RadiusAttr(RadiusAttrType.UserName, Encoding.UTF8.GetBytes(O.User!)));

            string effectivePass = promptResp ?? O.Pass ?? "";

            // 認証方式別の属性付与
            if (O.AuthMethod == "chap")
            {
                // RFC 2865 / RFC 1994: CHAP-Challenge (Type 60) + CHAP-Password (Type 3)
                byte[] chapChallenge = new byte[16];
                RandomNumberGenerator.Fill(chapChallenge);
                byte[] chapPassword = Crypto.GenerateChapPassword(id, effectivePass, chapChallenge);

                p.Attrs.Add(new RadiusAttr(RadiusAttrType.ChapChallenge, chapChallenge));
                p.Attrs.Add(new RadiusAttr(RadiusAttrType.ChapPassword, chapPassword));
            }
            else if (O.AuthMethod == "mschapv2")
            {
                // RFC 2548 / RFC 2759: MS-CHAP-Challenge (311/11) + MS-CHAP2-Response (311/25)
                var ms = Crypto.CreateMsChap2Exchange(id, O.User!, effectivePass);
                _lastMsAuthChallenge = ms.AuthChallenge;
                _lastMsPeerChallenge = ms.PeerChallenge;
                _lastMsNtResponse = ms.NtResponse;

                p.Attrs.Add(RadiusAttr.CreateVsa(VendorId.Microsoft, MsVsaSubType.MsChapChallenge, ms.AuthChallenge));
                p.Attrs.Add(RadiusAttr.CreateVsa(VendorId.Microsoft, MsVsaSubType.MsChap2Response, ms.MsChap2ResponsePayload));
            }
            else
            {
                // 既定: PAP (User-Password)
                if (promptResp != null || O.Pass != null)
                {
                    byte[] enc = Crypto.EncryptPassword(effectivePass, auth, secret);
                    p.Attrs.Add(new RadiusAttr(RadiusAttrType.UserPassword, enc));
                }
            }

            if (state != null) p.Attrs.Add(new RadiusAttr(RadiusAttrType.State, state));

            AddStandardNasAndExtraAttrs(p, O, localIp, forceMsgAuth: false);

            return p;
        }

        /// <summary>
        /// RADIUS リクエストパケットをエンコードし、リトライ制御付きで送受信・パース・署名検証までを一貫して実行します。
        /// </summary>
        public static (RadiusPacket? Packet, int ErrorCode) SendAndReceivePacket(
            ITransport t,
            RadiusPacket req,
            byte[] secret,
            Options o,
            string sendLabel,
            string sendFlow,
            string defaultRecvFlow,
            string? buildDesc = null,
            bool logWaiting = false,
            string verifyFlow = "",
            bool useAuthenticatorFlowOnFinalResponse = false,
            bool requireMessageAuth = false)
        {
            byte[] rawReq = req.Encode(secret);
            if (buildDesc != null)
            {
                Progress.Log("BUILD", PState.Ok, $"{buildDesc} id={req.Identifier} 属性数={req.Attrs.Count} パケット長={rawReq.Length} バイト", sendFlow);
            }
            if (!o.Brief) Printer.PrintPacket(req, $"[{sendFlow}] 送信 {sendLabel}", !o.NoHex);

            int maxAttempts = o.RadSec ? 1 : 1 + o.Retries;
            byte[]? rawResp = null;
            var sw = Stopwatch.StartNew();

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                Progress.Log("SEND", PState.Ok, $"{rawReq.Length} バイト送信 (試行 {attempt}/{maxAttempts})", sendFlow);
                t.Send(rawReq);

                if (logWaiting)
                {
                    Progress.Log("RECV", PState.Info, $"応答待機 (タイムアウト {o.Timeout}秒)", defaultRecvFlow);
                }

                sw.Restart();
                rawResp = t.Receive(o.Timeout * 1000);
                sw.Stop();
                if (rawResp != null) break;

                if (attempt < maxAttempts)
                {
                    Progress.Log("RECV", PState.Warn, $"タイムアウト ({o.Timeout}秒)、再送", defaultRecvFlow);
                }
            }

            if (rawResp == null)
            {
                Progress.Log("RECV", PState.Fail, $"サーバーから応答がありませんでした ({maxAttempts} 回試行)", defaultRecvFlow);
                return (null, 3);
            }

            RadiusPacket resp;
            try
            {
                resp = RadiusPacket.Parse(rawResp, 0, rawResp.Length);
            }
            catch (Exception ex)
            {
                Progress.Log("RECV", PState.Fail, $"不正な応答パケットを受信しました: {ex.Message}", defaultRecvFlow);
                return (null, 5);
            }

            long rtt = sw.ElapsedMilliseconds;
            string recvFlow = useAuthenticatorFlowOnFinalResponse &&
                              (resp.Code == RadiusCode.AccessAccept || resp.Code == RadiusCode.AccessReject)
                ? "Authenticator <-- RADIUS"
                : defaultRecvFlow;

            Progress.Log("RECV", PState.Ok, $"{Dict.CodeName(resp.Code)} (コード {resp.Code}) id={resp.Identifier}, {rawResp.Length} バイト, RTT {rtt} ms", recvFlow);

            if (!o.Brief) Printer.PrintPacket(resp, $"[{recvFlow}] 受信 {Dict.CodeName(resp.Code)}", !o.NoHex);

            // レスポンス検証 (接続試験用のため、フォーマットや署名の異常は警告報告して後続の検証へ進む)
            bool verifyOk = true;

            if (resp.Malformed)
            {
                Progress.Log("VERIFY", PState.Warn, "パケットヘッダ長または属性フォーマットに異常があります (Malformed Packet、試験を継続)", verifyFlow);
                verifyOk = false;
            }
            if (resp.Identifier != req.Identifier)
            {
                Progress.Log("VERIFY", PState.Warn, $"識別子 (Identifier) 不一致: 送信={req.Identifier}, 受信={resp.Identifier} (試験を継続)", verifyFlow);
                verifyOk = false;
            }

            if (!Crypto.VerifyResponseAuth(rawResp, req.Authenticator, secret))
            {
                if (o.RadSec)
                {
                    Progress.Log("VERIFY", PState.Warn, "Response Authenticator 不一致 (RFC 6614 RadSec: TLS 暗号化により完全性は保護されています)", verifyFlow);
                }
                else
                {
                    Progress.Log("VERIFY", PState.Warn, "Response Authenticator 検証不一致 (共有シークレット不一致または改ざんの可能性、試験を継続)", verifyFlow);
                    verifyOk = false;
                }
            }

            if (!Crypto.VerifyMessageAuth(rawResp, req.Authenticator, secret, requirePresent: requireMessageAuth))
            {
                string msgAuthWarn = requireMessageAuth
                    ? "Message-Authenticator 検証不一致または属性欠落 (RFC 3579 / BlastRADIUS 対策、試験を継続)"
                    : "Message-Authenticator 検証不一致 (試験を継続)";
                Progress.Log("VERIFY", PState.Warn, msgAuthWarn, verifyFlow);
                verifyOk = false;
            }

            if (verifyOk)
            {
                Progress.Log("VERIFY", PState.Ok, "パケット長/ID 正常, Response Authenticator 正常, Message-Authenticator 正常", verifyFlow);
            }

            return (resp, 0);
        }

        private static int RunAuth(ITransport t, byte[] secret)
        {
            byte id = (byte)RandomNumberGenerator.GetInt32(0, 256);

            byte[]? state = null;
            string? promptResponse = null;

            for (int round = 1; round <= 8; round++)
            {
                // RFC 2865 Section 3 / RFC 5080: 各 Access-Request ごとに毎回新しい乱数 Authenticator を生成する
                // (同一 Authenticator の再利用は PAP パスワードの XOR キーストリーム漏洩やリプレイ脆弱性の原因となる)
                byte[] reqAuth = new byte[16];
                RandomNumberGenerator.Fill(reqAuth);

                var req = BuildRequest(id, reqAuth, secret, state, promptResponse, t.LocalEndPoint?.Address);

                string methodTag = O.StatusServer ? "" : $" [{O.AuthMethod.ToUpperInvariant()}]";
                string reqDesc = O.StatusServer ? "Status-Server" : (round == 1 ? $"Access-Request{methodTag}" : $"Access-Request{methodTag} (ラウンド {round})");
                string sendFlow = O.StatusServer ? "Supplicant --> RADIUS" : "Authenticator --> RADIUS";
                string recvFlow = O.StatusServer ? "Supplicant <-- RADIUS" : "Authenticator <-- RADIUS";

                var (resp, errCode) = SendAndReceivePacket(
                    t, req, secret, O,
                    sendLabel: reqDesc,
                    sendFlow: sendFlow,
                    defaultRecvFlow: recvFlow,
                    buildDesc: reqDesc,
                    logWaiting: true);

                if (resp == null) return errCode;

                // 結果判定 (RFC 2865: 複数の Reply-Message がある場合は結合、制御文字・エスケープシーケンスは無害化)
                var replyMsgs = new System.Collections.Generic.List<string>();
                foreach (var a in resp.Attrs)
                {
                    if (a.Type == RadiusAttrType.ReplyMessage && a.Value.Length > 0)
                        replyMsgs.Add(Printer.SanitizeControlChars(Encoding.UTF8.GetString(a.Value)));
                }
                string replyNote = replyMsgs.Count > 0 ? $" (Reply-Message: \"{string.Join(" / ", replyMsgs)}\")" : "";

                // MS-CHAPv2 の相互認証検証
                if (O.AuthMethod == "mschapv2" && _lastMsAuthChallenge != null && _lastMsPeerChallenge != null && _lastMsNtResponse != null)
                {
                    var msSuccess = resp.GetMsVsa(MsVsaSubType.MsChap2Success);
                    if (msSuccess.HasValue)
                    {
                        string succStr = Encoding.ASCII.GetString(msSuccess.Value.SubData);
                        string expectedAuth = Crypto.GenerateAuthenticatorResponse(O.Pass!, _lastMsNtResponse, _lastMsPeerChallenge, _lastMsAuthChallenge, O.User!);
                        if (Crypto.VerifyMsChap2SuccessString(succStr, expectedAuth))
                            Progress.Info("VERIFY", $"MS-CHAPv2 相互認証成功（サーバー署名一致: S={expectedAuth}）");
                        else
                        {
                            Progress.Log("VERIFY", PState.Fail, $"MS-CHAPv2 サーバー相互認証不一致 (偽サーバーの可能性): 受信=\"{Printer.SanitizeControlChars(succStr)}\", 期待値=\"S={expectedAuth}\"");
                            if (resp.Code == RadiusCode.AccessAccept)
                            {
                                Progress.Log("RESULT", PState.Fail, "MS-CHAPv2 相互認証 (RFC 2759) に失敗したため Access-Accept を拒否しました。", recvFlow);
                                return 1;
                            }
                        }
                    }
                    else if (resp.Code == RadiusCode.AccessAccept)
                    {
                        Progress.Log("VERIFY", PState.Warn, "MS-CHAPv2 Access-Accept に MS-CHAP2-Success (VSA 311/26) が含まれていません (相互認証未実施)");
                    }

                    var msError = resp.GetMsVsa(MsVsaSubType.MsChapError);
                    if (msError.HasValue)
                    {
                        string errStr = Printer.SanitizeControlChars(Encoding.ASCII.GetString(msError.Value.SubData));
                        string errNote = errStr.IndexOf("E=691", StringComparison.OrdinalIgnoreCase) >= 0
                            ? " [E=691: 認証失敗（パスワード誤りまたはユーザーが存在しません）]"
                            : "";
                        Progress.Info("RESULT", $"MS-CHAP-Error: \"{errStr}\"{errNote}");
                    }
                }

                switch (resp.Code)
                {
                    case RadiusCode.AccessAccept:
                        Progress.Log("RESULT", PState.Ok, O.StatusServer ? "サーバー生存確認成功: Access-Accept" : $"認証成功: Access-Accept{replyNote}", recvFlow);
                        return 0;
                    case RadiusCode.AccessReject:
                        Progress.Log("RESULT", PState.Fail, $"認証拒否: Access-Reject{replyNote}", recvFlow);
                        return 1;
                    case RadiusCode.AccessChallenge:
                        state = resp.Get(RadiusAttrType.State);
                        Progress.Log("RESULT", PState.Warn, $"Access-Challenge 受信 (ラウンド {round}){replyNote}", recvFlow);
                        if (Out.PromptFunc != null)
                        {
                            promptResponse = Out.PromptFunc("チャレンジ応答（ワンタイムパスワード等）を入力してください: ");
                            if (!string.IsNullOrEmpty(promptResponse))
                            {
                                id++;
                                continue;
                            }
                        }
                        else if (Out.Prompt != null && !Console.IsInputRedirected)
                        {
                            Out.Prompt("チャレンジ応答を入力してください: ");
                            promptResponse = Console.ReadLine();
                            if (!string.IsNullOrEmpty(promptResponse))
                            {
                                id++;
                                continue;
                            }
                        }
                        Progress.Log("RESULT", PState.Ok, $"Access-Challenge を受領しました (対話プロンプトなしのため完了){replyNote}", recvFlow);
                        return 0;
                    default:
                        Progress.Log("RESULT", PState.Warn, $"想定外の応答コードを受信しました: {resp.Code} ({Dict.CodeName(resp.Code)}){replyNote}");
                        return 1;
                }
            }
            Progress.Log("RESULT", PState.Fail, "Access-Challenge のラウンド数が上限（8回）に達しました。");
            return 4;
        }

        private static IPAddress ResolveServerAddress(string serverHost)
        {
            if (IPAddress.TryParse(serverHost, out var parsed)) return parsed;

            var addrs = Dns.GetHostAddresses(serverHost);
            if (O.Ipv6)
            {
                return Array.Find(addrs, a => a.AddressFamily == AddressFamily.InterNetworkV6)
                    ?? throw new InvalidOperationException($"ホスト '{serverHost}' の IPv6 (AAAA) アドレスが見つかりませんでした。");
            }
            if (O.Ipv4)
            {
                return Array.Find(addrs, a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? throw new InvalidOperationException($"ホスト '{serverHost}' の IPv4 (A) アドレスが見つかりませんでした。");
            }

            // デフォルト: IPv4 を優先、存在しなければ IPv6
            return Array.Find(addrs, a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? Array.Find(addrs, a => a.AddressFamily == AddressFamily.InterNetworkV6)
                ?? (addrs.Length > 0 ? addrs[0] : throw new InvalidOperationException("ホストのアドレスを取得できませんでした。"));
        }

        private static int RunInner()
        {
            string modeDesc = O.RadSec ? "RadSec(TLS)" : "RADIUS/UDP";
            if (!O.StatusServer) modeDesc += $" ({O.AuthMethod.ToUpperInvariant()})";

            Progress.Log("INIT", PState.Ok, $"モード={modeDesc}, サーバー={O.Server}:{O.Port}, ユーザー={O.User ?? "(なし)"}, タイムアウト={O.Timeout}秒{(O.StatusServer ? ", Status-Server" : (O.TlsOnly ? ", TLS専用テスト" : ""))}");

            TlsContext? tls = null;
            ITransport t;
            if (O.UsesTls)
            {
                tls = new TlsContext(O, "TLS");
                try { tls.Load(); }
                catch (Exception ex)
                {
                    Progress.Log("INIT", PState.Fail, $"証明書読み込みエラー: {ex.Message}");
                    return 2;
                }
            }

            if (O.RadSec) t = new RadSecTransport(O, tls!);
            else
            {
                Progress.Skip("TLS", "未使用 (プレーン RADIUS/UDP)");
                t = new UdpTransport();
            }

            // 名前解決
            IPAddress ip;
            try
            {
                ip = ResolveServerAddress(O.Server!);
                string ipFamily = ip.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
                Progress.Log("RESOLVE", PState.Ok, $"{O.Server} -> [{ipFamily}] {ip}", "Supplicant --> DNS");
            }
            catch (Exception ex)
            {
                Progress.Log("RESOLVE", PState.Fail, $"'{O.Server}' の名前解決に失敗しました: {ex.Message}", "Supplicant --> DNS");
                return 3;
            }

            try
            {
                if (!t.Open(new IPEndPoint(ip, O.Port))) return 3;
                if (O.TlsOnly)
                {
                    Progress.Skip("BUILD", "スキップ (TLS専用テスト)");
                    Progress.Skip("SEND", "スキップ (TLS専用テスト)");
                    Progress.Skip("RECV", "スキップ (TLS専用テスト)");
                    Progress.Skip("VERIFY", "スキップ (TLS専用テスト)");
                    Progress.Log("RESULT", PState.Ok, "TLS 接続確立完了（RADIUS リクエストは未送信）", "Supplicant <--> RADIUS");
                    return 0;
                }

                byte[] secret = Encoding.UTF8.GetBytes(O.Secret!);
                if (O.Eap != null)
                {
                    var eapSession = new EapSession(O, t, secret, tls!);
                    return eapSession.Run();
                }
                return RunAuth(t, secret);
            }
            finally
            {
                t.Close();
            }
        }

        public static int Run(Options o)
        {
            O = o;
            ResetLocalIpCache();
            Progress.Reset();
            int rc;
            try
            {
                rc = RunInner();
            }
            catch (Exception ex)
            {
                Progress.Log("RESULT", PState.Fail, $"予期せぬエラーが発生しました: {ex.GetType().Name}: {ex.Message}");
                rc = 3;
            }
            Progress.PrintSummary();
            return rc;
        }
    }
}
