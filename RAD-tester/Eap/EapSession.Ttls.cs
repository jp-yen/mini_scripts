// EapSession.Ttls.cs - EAP-TTLS 内部認証 (RFC 5281)

using System;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;

namespace RadiusTest
{
    public partial class EapSession
    {
        // --------------------------------------------------------------
        // EAP-TTLS 内部認証 (RFC 5281 / Diameter AVP: PAP, MS-CHAPv2, CHAP)
        // --------------------------------------------------------------
        private int RunTtlsInner(SslStream ssl, EapTlsTransportStream vStream, byte curEapId)
        {
            string innerMethod = (_o.TtlsInner ?? "pap").ToLowerInvariant();
            Progress.Log("BUILD", PState.Ok, $"EAP-TTLS 内部 {innerMethod.ToUpperInvariant()} 認証を開始します: ユーザー=\"{_o.User}\"...", "Supplicant --> RADIUS");

            byte[] avpUser = CreateAvp(RadiusAttrType.UserName, Encoding.UTF8.GetBytes(_o.User!));
            byte[] innerPayload;

            if (innerMethod == "chap")
            {
                // RFC 2865 / RFC 1994: CHAP-Challenge (Type 60) + CHAP-Password (Type 3)
                byte[] chapChallenge = new byte[16];
                RandomNumberGenerator.Fill(chapChallenge);
                byte[] chapPassword = Crypto.GenerateChapPassword(curEapId, _o.Pass ?? "", chapChallenge);

                byte[] avpChallenge = CreateAvp(RadiusAttrType.ChapChallenge, chapChallenge);
                byte[] avpPass = CreateAvp(RadiusAttrType.ChapPassword, chapPassword);

                innerPayload = new byte[avpUser.Length + avpChallenge.Length + avpPass.Length];
                Buffer.BlockCopy(avpUser, 0, innerPayload, 0, avpUser.Length);
                Buffer.BlockCopy(avpChallenge, 0, innerPayload, avpUser.Length, avpChallenge.Length);
                Buffer.BlockCopy(avpPass, 0, innerPayload, avpUser.Length + avpChallenge.Length, avpPass.Length);
            }
            else if (innerMethod == "mschapv2")
            {
                // RFC 2548 / RFC 2759: MS-CHAP-Challenge (311/11) + MS-CHAP2-Response (311/25)
                var ms = Crypto.CreateMsChap2Exchange(curEapId, _o.User!, _o.Pass ?? "");
                byte[] avpChallenge = CreateVendorAvp(VendorId.Microsoft, MsVsaSubType.MsChapChallenge, ms.AuthChallenge);
                byte[] avpResponse = CreateVendorAvp(VendorId.Microsoft, MsVsaSubType.MsChap2Response, ms.MsChap2ResponsePayload);

                innerPayload = new byte[avpUser.Length + avpChallenge.Length + avpResponse.Length];
                Buffer.BlockCopy(avpUser, 0, innerPayload, 0, avpUser.Length);
                Buffer.BlockCopy(avpChallenge, 0, innerPayload, avpUser.Length, avpChallenge.Length);
                Buffer.BlockCopy(avpResponse, 0, innerPayload, avpUser.Length + avpChallenge.Length, avpResponse.Length);
            }
            else // 既定: PAP
            {
                byte[] avpPass = CreateAvp(RadiusAttrType.UserPassword, Encoding.UTF8.GetBytes(_o.Pass ?? ""));
                innerPayload = new byte[avpUser.Length + avpPass.Length];
                Buffer.BlockCopy(avpUser, 0, innerPayload, 0, avpUser.Length);
                Buffer.BlockCopy(avpPass, 0, innerPayload, avpUser.Length, avpPass.Length);
            }

            ssl.Write(innerPayload, 0, innerPayload.Length);
            ssl.Flush();

            return SendFinalTlsAndWaitAccept("EAP-TTLS", vStream, curEapId);
        }
    }
}
