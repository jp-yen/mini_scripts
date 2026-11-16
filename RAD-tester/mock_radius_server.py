#!/usr/bin/env python3
"""
mock_radius_server.py - RADIUS 模擬サーバー (異常系テスト・過酷ファジング対応)
様々な異常パケット・境界値パケット・プロトコル爆弾をクライアントに返信して耐性をテストします。
"""

import sys
import os
import socket
import ssl
import subprocess
import hashlib
import hmac
import argparse
import struct

SECRET = b"testing123"

def add_message_auth(code, req_id, req_auth, attrs=b"", secret=SECRET):
    """RFC 3579 / BlastRADIUS 対応: Message-Authenticator (Type 80) を正しく計算して属性末尾に付与します。"""
    mac_placeholder = struct.pack("!BB", 80, 18) + (b"\x00" * 16)
    all_attrs = attrs + mac_placeholder
    pkt_len = 20 + len(all_attrs)
    msg_for_hmac = struct.pack("!BBH", code, req_id, pkt_len) + req_auth + all_attrs
    mac = hmac.new(secret, msg_for_hmac, hashlib.md5).digest()
    return attrs + struct.pack("!BB", 80, 18) + mac

# セッションを跨いだマルチパケット検証用の状態保持
_SESSION_STATE = {}

def pack_eap_attr(eap_pkt):
    """RFC 3579: EAP-Message (Type 79) を 253 バイトごとに複数属性へ分割してパックします。"""
    out = bytearray()
    for i in range(0, len(eap_pkt), 253):
        chunk = eap_pkt[i:i + 253]
        out.extend(struct.pack("!BB", 79, 2 + len(chunk)))
        out.extend(chunk)
    return bytes(out)

class PeapMockSession:
    """ssl.MemoryBIO を用いて PEAP (TLS トンネル + 内部 EAP-GTC + Result-TLV) を完遂する模擬セッション。"""
    def __init__(self, drop_final_accept=True, cert_file="test_cert.pem", key_file="test_key.pem"):
        ensure_test_cert(cert_file, key_file)
        self.drop_final_accept = drop_final_accept
        self.ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        self.ctx.load_cert_chain(certfile=cert_file, keyfile=key_file)
        self.ctx.minimum_version = ssl.TLSVersion.TLSv1_2
        self.in_bio = ssl.MemoryBIO()
        self.out_bio = ssl.MemoryBIO()
        self.ssl_obj = self.ctx.wrap_bio(self.in_bio, self.out_bio, server_side=True)
        self.stage = "init"  # init -> tls_hs -> inner_id -> inner_gtc -> inner_tlv -> done
        self.tls_rx_buf = bytearray()
        self.tls_tx_queue = bytearray()
        self.tls_tx_total = 0
        self.tls_tx_first = True

    def _next_tx_eap_fragment(self, eap_id, version_flag=0x00, mtu=900):
        if not self.tls_tx_queue:
            return None
        max_chunk = (mtu - 10) if self.tls_tx_first else (mtu - 6)
        chunk = bytes(self.tls_tx_queue[:max_chunk])
        del self.tls_tx_queue[:max_chunk]
        more = len(self.tls_tx_queue) > 0
        flags = version_flag
        if self.tls_tx_first:
            flags |= 0x80
        if more:
            flags |= 0x40
        if self.tls_tx_first:
            payload = struct.pack("!BI", flags, self.tls_tx_total) + chunk
        else:
            payload = struct.pack("!B", flags) + chunk
        self.tls_tx_first = False
        eap_pkt = struct.pack("!BBHB", 1, eap_id, 5 + len(payload), 25) + payload
        return eap_pkt

    def _queue_tls_out(self):
        out = self.out_bio.read()
        if out:
            self.tls_tx_queue.extend(out)
            self.tls_tx_total = len(self.tls_tx_queue)
            self.tls_tx_first = True

    def handle_request(self, req_data):
        req_code, req_id, _ = struct.unpack("!BBH", req_data[:4])
        req_auth = req_data[4:20]

        # EAP-Message (Type 79) を連結取得
        eap_raw = bytearray()
        cur = 20
        while cur + 2 <= len(req_data):
            atype = req_data[cur]
            alen = req_data[cur + 1]
            if alen < 2 or cur + alen > len(req_data):
                break
            if atype == 79 and alen > 2:
                eap_raw.extend(req_data[cur + 2:cur + alen])
            cur += alen

        if len(eap_raw) < 5:
            return None
        eap_id = eap_raw[1]
        eap_type = eap_raw[4]
        next_eap_id = (eap_id + 1) % 256

        # 初期 Identity 受信時
        if self.stage == "init" and eap_type == 1:
            self.stage = "tls_hs"
            eap_pkt = struct.pack("!BBHBB", 1, next_eap_id, 6, 25, 0x20)
            attrs = add_message_auth(11, req_id, req_auth, pack_eap_attr(eap_pkt))
            return make_radius_response(11, req_id, req_auth, attrs)

        if eap_type != 25 or len(eap_raw) < 6:
            return None

        flags = eap_raw[5]
        off = 6 + (4 if (flags & 0x80) else 0)
        if len(eap_raw) > off:
            self.tls_rx_buf.extend(eap_raw[off:])

        # クライアント側フラグメンテーション途中なら ACK を返す
        if (flags & 0x40) != 0:
            eap_pkt = struct.pack("!BBHBB", 1, next_eap_id, 6, 25, 0x00)
            attrs = add_message_auth(11, req_id, req_auth, pack_eap_attr(eap_pkt))
            return make_radius_response(11, req_id, req_auth, attrs)

        # サーバー側送信キューに残りがあれば次のフラグメントを返す
        if self.tls_tx_queue:
            frag = self._next_tx_eap_fragment(next_eap_id)
            attrs = add_message_auth(11, req_id, req_auth, pack_eap_attr(frag))
            return make_radius_response(11, req_id, req_auth, attrs)

        # 受信済み TLS データを BIO へ投入
        if self.tls_rx_buf:
            self.in_bio.write(bytes(self.tls_rx_buf))
            self.tls_rx_buf.clear()

        # TLS ハンドシェイク進行
        if self.stage == "tls_hs":
            try:
                self.ssl_obj.do_handshake()
                # ハンドシェイク完了 → 続けて内部 Identity Request を書き込む
                self.stage = "inner_id"
                self.ssl_obj.write(b"\x01\x01\x00\x05\x01")
                self._queue_tls_out()
            except ssl.SSLWantReadError:
                self._queue_tls_out()

            frag = self._next_tx_eap_fragment(next_eap_id)
            if frag:
                attrs = add_message_auth(11, req_id, req_auth, pack_eap_attr(frag))
                return make_radius_response(11, req_id, req_auth, attrs)

        # 内部認証データの読み取り
        try:
            inner_rx = self.ssl_obj.read(4096)
        except ssl.SSLWantReadError:
            inner_rx = b""

        if self.stage == "inner_id" and inner_rx:
            self.stage = "inner_gtc"
            self.ssl_obj.write(b"\x06Password: ")
            self._queue_tls_out()
            frag = self._next_tx_eap_fragment(next_eap_id)
            attrs = add_message_auth(11, req_id, req_auth, pack_eap_attr(frag))
            return make_radius_response(11, req_id, req_auth, attrs)

        if self.stage == "inner_gtc" and inner_rx:
            self.stage = "inner_tlv"
            # EAP-TLV Result (Success=1)
            self.ssl_obj.write(b"\x01\x02\x00\x0b\x21\x80\x03\x00\x02\x00\x01")
            self._queue_tls_out()
            frag = self._next_tx_eap_fragment(next_eap_id)
            attrs = add_message_auth(11, req_id, req_auth, pack_eap_attr(frag))
            return make_radius_response(11, req_id, req_auth, attrs)

        if self.stage == "inner_tlv" and (inner_rx or len(eap_raw) == 6):
            self.stage = "done"
            if self.drop_final_accept:
                # 異常系: Phase 2 成功後に Access-Accept を返さず空の Access-Challenge で終わらせる
                eap_pkt = struct.pack("!BBHBB", 1, next_eap_id, 6, 25, 0x00)
                attrs = add_message_auth(11, req_id, req_auth, pack_eap_attr(eap_pkt))
                return make_radius_response(11, req_id, req_auth, attrs)
            else:
                eap_succ = struct.pack("!BBH", 3, eap_id, 4)
                attrs = add_message_auth(2, req_id, req_auth, pack_eap_attr(eap_succ))
                return make_radius_response(2, req_id, req_auth, attrs)

        if self.stage == "done":
            if self.drop_final_accept:
                # ACK に対しても Access-Accept を返さず Access-Challenge を返す
                eap_pkt = struct.pack("!BBHBB", 1, next_eap_id, 6, 25, 0x00)
                attrs = add_message_auth(11, req_id, req_auth, pack_eap_attr(eap_pkt))
                return make_radius_response(11, req_id, req_auth, attrs)
            else:
                eap_succ = struct.pack("!BBH", 3, eap_id, 4)
                attrs = add_message_auth(2, req_id, req_auth, pack_eap_attr(eap_succ))
                return make_radius_response(2, req_id, req_auth, attrs)

        return None

def make_radius_response(code, req_id, req_auth, attrs=b"", secret=SECRET, corrupt_auth=False):
    pkt_len = 20 + len(attrs)
    # 1. ヘッダ生成 (Authenticator 部分は Request Authenticator を一時配置)
    header_for_hash = struct.pack("!BBH", code, req_id, pkt_len) + req_auth + attrs + secret
    resp_auth = hashlib.md5(header_for_hash).digest()
    if corrupt_auth:
        # 意図的にオーセンティケータを破壊
        resp_auth = bytes([b ^ 0xFF for b in resp_auth])
    return struct.pack("!BBH", code, req_id, pkt_len) + resp_auth + attrs

def get_req_eap_info(req_data):
    """リクエスト内の EAP-Message (Type 79) から (eap_id, eap_type) を抽出します。"""
    if len(req_data) < 20:
        return (1, 0)
    cur = 20
    while cur + 2 <= len(req_data):
        atype = req_data[cur]
        alen = req_data[cur + 1]
        if alen < 2 or cur + alen > len(req_data):
            break
        if atype == 79 and alen >= 7:
            eap_id = req_data[cur + 3]
            eap_type = req_data[cur + 6]
            return (eap_id, eap_type)
        cur += alen
    return (1, 0)

def generate_response(mode, req_data, verbose=True):
    if len(req_data) < 20:
        return None
    req_code, req_id, req_len = struct.unpack("!BBH", req_data[:4])
    req_auth = req_data[4:20]

    if verbose:
        print(f"[*] リクエスト受信: Code={req_code}, ID={req_id}, Len={req_len}, Mode={mode}")

    if mode == "valid_accept":
        # 正常な Access-Accept (Reply-Message 付き)
        msg = "Authentication Successful (Mock Server)".encode("utf-8")
        attr_reply = struct.pack("!BB", 18, 2 + len(msg)) + msg
        return make_radius_response(2, req_id, req_auth, attr_reply)

    elif mode == "valid_reject":
        # 正常な Access-Reject
        msg = "Authentication Rejected (Mock Server)".encode("utf-8")
        attr_reply = struct.pack("!BB", 18, 2 + len(msg)) + msg
        return make_radius_response(3, req_id, req_auth, attr_reply)

    elif mode == "short_packet_10":
        # パケット長 10 バイト (ヘッダ 20 バイト未満の短小異常)
        return b"\x02\x01\x00\x0a\x01\x02\x03\x04\x05\x06"

    elif mode == "short_packet_3":
        # 3 バイトの極小データ
        return b"\x02\x01\x00"

    elif mode == "length_overflow":
        # Length フィールドが 1000 バイトと詐称 (実データは 20 バイト)
        auth = hashlib.md5(b"dummy").digest()
        return struct.pack("!BBH", 2, req_id, 1000) + auth

    elif mode == "length_underflow":
        # Length フィールドが 10 バイト (< 20 バイト)
        auth = hashlib.md5(b"dummy").digest()
        return struct.pack("!BBH", 2, req_id, 10) + auth

    elif mode == "attr_truncated":
        # 属性長が 30 バイトとあるが、バッファ終端まで 5 バイトしかない
        bad_attr = struct.pack("!BB", 18, 30) + b"abc"
        return make_radius_response(2, req_id, req_auth, bad_attr)

    elif mode == "attr_zero_len":
        # 属性長フィールドが 0 (RFC 2865 では最低 2 バイト必要)
        bad_attr = struct.pack("!BB", 18, 0)
        return make_radius_response(2, req_id, req_auth, bad_attr)

    elif mode == "vsa_truncated":
        # Vendor 311 (Microsoft), SubType=2 (MS-CHAP-Error), SubLen=200 だが実データは 4 バイト
        vsa_data = struct.pack("!IBB", 311, 2, 200) + b"fail"
        vsa_attr = struct.pack("!BB", 26, 2 + len(vsa_data)) + vsa_data
        return make_radius_response(11, req_id, req_auth, vsa_attr)

    elif mode == "vsa_invalid_len":
        # VSA (Type 26) で属性値長が 4 バイト (< 6 バイトヘッダ)
        bad_vsa = struct.pack("!BB", 26, 6) + b"1234"
        return make_radius_response(2, req_id, req_auth, bad_vsa)

    elif mode == "eap_truncated":
        # EAP-Message (Type 79): EAP Length=100 だが実データは 4 バイト
        eap_data = struct.pack("!BBH", 1, 1, 100)
        eap_attr = struct.pack("!BB", 79, 2 + len(eap_data)) + eap_data
        return make_radius_response(11, req_id, req_auth, eap_attr)

    elif mode == "eap_no_type":
        # EAP-Message (Type 79): Code=1 (Request), Length=4 (Type フィールドなし)
        eap_data = struct.pack("!BBH", 1, 1, 4)
        eap_attr = struct.pack("!BB", 79, 2 + len(eap_data)) + eap_data
        return make_radius_response(11, req_id, req_auth, eap_attr)

    elif mode == "eap_empty_flags":
        # EAP-Message (Type 79): Code=1, ID=1, Length=5, Type=25(PEAP) だが Flags バイトが欠落 (Data=0バイト)
        eap_data = struct.pack("!BBHB", 1, 1, 5, 25)
        eap_attr = struct.pack("!BB", 79, 2 + len(eap_data)) + eap_data
        return make_radius_response(11, req_id, req_auth, eap_attr)

    elif mode == "eap_peap_start_corrupt":
        # PEAP Start (Type 25), Start + Length フラグ (0xA0) があるが 4バイトの Length フィールドが欠落
        eap_data = struct.pack("!BBHBB", 1, 1, 6, 25, 0xA0)
        eap_attr = struct.pack("!BB", 79, 2 + len(eap_data)) + eap_data
        return make_radius_response(11, req_id, req_auth, eap_attr)

    elif mode == "eap_fragment_bomb":
        # 1回目は正常な PEAP Start (0x20) を返し、2回目以降は More Fragments (0x40) を無限に返し続ける爆弾
        eap_id, eap_type = get_req_eap_info(req_data)
        if eap_type == 1:
            eap_data = struct.pack("!BBHBB", 1, (eap_id + 1) % 256, 6, 25, 0x20)
        else:
            chunk = b"\x16\x03\x03\x00\x20" + (b"X" * 27)
            eap_data = struct.pack("!BBHBB", 1, (eap_id + 1) % 256, 6 + len(chunk), 25, 0x40) + chunk
        eap_attr = struct.pack("!BB", 79, 2 + len(eap_data)) + eap_data
        return make_radius_response(11, req_id, req_auth, eap_attr)

    elif mode == "eap_declared_len_bomb":
        # 1回目は正常な PEAP Start (0x20)、2回目に TLS 宣言長 2GB (0x7FFFFFFF) を詐称するメモリ枯渇爆弾
        eap_id, eap_type = get_req_eap_info(req_data)
        if eap_type == 1:
            eap_data = struct.pack("!BBHBB", 1, (eap_id + 1) % 256, 6, 25, 0x20)
        else:
            eap_data = struct.pack("!BBHBBI", 1, (eap_id + 1) % 256, 18, 25, 0xC0, 0x7FFFFFFF) + (b"Z" * 8)
        eap_attr = struct.pack("!BB", 79, 2 + len(eap_data)) + eap_data
        return make_radius_response(11, req_id, req_auth, eap_attr)

    elif mode == "bad_auth":
        # 不正な Response Authenticator
        return make_radius_response(2, req_id, req_auth, corrupt_auth=True)

    elif mode == "bad_msg_auth":
        # Response Authenticator は正常だが、Message-Authenticator (Type 80) の HMAC-MD5 が改ざん
        bad_mac_attr = struct.pack("!BB", 80, 18) + (b"\xde\xad\xbe\xef" * 4)
        return make_radius_response(2, req_id, req_auth, bad_mac_attr)

    elif mode == "invalid_msg_auth_len":
        # Message-Authenticator (Type 80) の長さが 18 バイトではなく 6 バイトの異常サイズ
        bad_mac_attr = struct.pack("!BB", 80, 6) + b"1234"
        return make_radius_response(2, req_id, req_auth, bad_mac_attr)

    elif mode == "duplicate_msg_auth":
        # Message-Authenticator (Type 80) が 1 パケット内に 2 個存在する (BlastRADIUS 異常系)
        mac1 = struct.pack("!BB", 80, 18) + (b"\x00" * 16)
        mac2 = struct.pack("!BB", 80, 18) + (b"\x00" * 16)
        return make_radius_response(2, req_id, req_auth, mac1 + mac2)

    elif mode == "id_mismatch":
        # リクエストと異なる Identifier (ID + 1)
        return make_radius_response(2, (req_id + 1) % 256, req_auth)

    elif mode == "jumbo_packet_5000":
        # RFC 2865 上限 (4096 バイト) を超える 5000 バイトの巨大 UDP パケット
        # 250 バイト属性 (Type=18, Len=252) x 19 個 + 192 バイト属性 = 4980 バイト属性 + 20B ヘッダ = 5000 バイト
        attrs = (struct.pack("!BB", 18, 252) + (b"A" * 250)) * 19 + (struct.pack("!BB", 18, 192) + (b"B" * 190))
        return make_radius_response(2, req_id, req_auth, attrs)

    elif mode == "attr_spam_1500":
        # 1 パケット内に空の Reply-Message (Type=18, Len=2) を 1500 個詰め込んだ高密度スパム (計 3020 バイト)
        attrs = struct.pack("!BB", 18, 2) * 1500
        return make_radius_response(2, req_id, req_auth, attrs)

    elif mode == "invalid_utf8_control":
        # 不正な UTF-8 バイト列、NULL バイト、制御文字、ANSI エスケープを含む Reply-Message
        evil_bytes = b"Null:\x00 BadUTF8:\xff\xfe\x80\x81 Ctrl:\x01\x02\x07\x08 ANSI:\x1b[31mRED\x1b[0m\r\nNextLine"
        attr = struct.pack("!BB", 18, 2 + len(evil_bytes)) + evil_bytes
        return make_radius_response(2, req_id, req_auth, attr)

    elif mode == "peap_full_valid":
        eap_id, eap_type = get_req_eap_info(req_data)
        if eap_type == 1 or "peap_session" not in _SESSION_STATE:
            _SESSION_STATE["peap_session"] = PeapMockSession(drop_final_accept=False)
        return _SESSION_STATE["peap_session"].handle_request(req_data)

    elif mode == "peap_missing_final_accept":
        eap_id, eap_type = get_req_eap_info(req_data)
        if eap_type == 1 or "peap_session" not in _SESSION_STATE:
            _SESSION_STATE["peap_session"] = PeapMockSession(drop_final_accept=True)
        return _SESSION_STATE["peap_session"].handle_request(req_data)

    elif mode == "unknown_code_99":
        # 未定義の RADIUS Code=99
        return make_radius_response(99, req_id, req_auth)

    elif mode == "cve_2023_52160_early_accept":
        # CVE-2023-52160 (パターン1): PEAP/TTLS の初期 Identity 直後 (TLS トンネル確立前) にいきなり Access-Accept を返す攻撃
        eap_success = struct.pack("!BBH", 3, 1, 4)
        eap_attr = struct.pack("!BB", 79, 2 + len(eap_success)) + eap_success
        attrs = add_message_auth(2, req_id, req_auth, eap_attr)
        return make_radius_response(2, req_id, req_auth, attrs)

    elif mode == "cve_2023_52160_mid_handshake":
        # CVE-2023-52160 (パターン2): 1回目は正常に PEAP Start を返すが、クライアントが TLS ClientHello を送ってきた直後に
        # TLS ハンドシェイクや Phase 2 内部認証をスキップしていきなり EAP-Success (Code 3) を返す攻撃
        eap_id, eap_type = get_req_eap_info(req_data)
        if eap_type == 1:
            eap_data = struct.pack("!BBHBB", 1, (eap_id + 1) % 256, 6, 25, 0x20)
            eap_attr = struct.pack("!BB", 79, 2 + len(eap_data)) + eap_data
            attrs = add_message_auth(11, req_id, req_auth, eap_attr)
            return make_radius_response(11, req_id, req_auth, attrs)
        else:
            eap_success = struct.pack("!BBH", 3, (eap_id + 1) % 256, 4)
            eap_attr = struct.pack("!BB", 79, 2 + len(eap_success)) + eap_success
            attrs = add_message_auth(2, req_id, req_auth, eap_attr)
            return make_radius_response(2, req_id, req_auth, attrs)

    elif mode == "blastradius_missing_eap_msgauth":
        # CVE-2024-3596 (BlastRADIUS / RFC 3579 Section 3.2):
        # EAP-Message (Type 79) を含む応答なのに Message-Authenticator (Type 80) を付与しないダウングレード・偽装攻撃
        eap_id, _ = get_req_eap_info(req_data)
        eap_fail = struct.pack("!BBH", 4, eap_id, 4)
        eap_attr = struct.pack("!BB", 79, 2 + len(eap_fail)) + eap_fail
        # 意図的に add_message_auth を呼ばずに Type 80 欠落で返信
        return make_radius_response(3, req_id, req_auth, eap_attr)

    elif mode == "req_auth_uniqueness_check":
        # RFC 2865 / RFC 5080: 複数回の EAP 往復において、クライアントが毎回異なる乱数 Request Authenticator を生成しているか検証
        eap_id, eap_type = get_req_eap_info(req_data)
        if eap_type == 1:
            # 1往復目 (Identity): Request Authenticator を記録し、EAP-GTC (Type 6) チャレンジを返す
            _SESSION_STATE["first_req_auth"] = req_auth
            prompt = b"Password: "
            eap_gtc = struct.pack("!BBHB", 1, (eap_id + 1) % 256, 5 + len(prompt), 6) + prompt
            eap_attr = struct.pack("!BB", 79, 2 + len(eap_gtc)) + eap_gtc
            attrs = add_message_auth(11, req_id, req_auth, eap_attr)
            return make_radius_response(11, req_id, req_auth, attrs)
        else:
            # 2往復目 (GTC Response): 1往復目の Request Authenticator と比較
            first_auth = _SESSION_STATE.get("first_req_auth")
            if first_auth is not None and first_auth == req_auth:
                # 使い回されていた場合はエラーメッセージを付けて Access-Reject (失敗)
                msg = b"VULNERABLE: Request Authenticator was reused across rounds!"
                attr_reply = struct.pack("!BB", 18, 2 + len(msg)) + msg
                return make_radius_response(3, req_id, req_auth, attr_reply)
            # 毎回新しい乱数になっていれば EAP-Success + Access-Accept
            eap_succ = struct.pack("!BBH", 3, eap_id, 4)
            msg = b"Request Authenticator uniqueness verified (RFC 2865/5080 OK)"
            attrs = struct.pack("!BB", 79, 2 + len(eap_succ)) + eap_succ + struct.pack("!BB", 18, 2 + len(msg)) + msg
            attrs = add_message_auth(2, req_id, req_auth, attrs)
            return make_radius_response(2, req_id, req_auth, attrs)

    elif mode == "mschap2_fake_server":
        # RFC 2759: 偽サーバーが不正な MS-CHAP2-Success (S=0000...0000) を載せて Access-Accept を返す攻撃
        fake_s = b"\x01S=0000000000000000000000000000000000000000"
        vsa_data = struct.pack("!IBB", 311, 26, 2 + len(fake_s)) + fake_s
        vsa_attr = struct.pack("!BB", 26, 2 + len(vsa_data)) + vsa_data
        return make_radius_response(2, req_id, req_auth, vsa_attr)

    else:
        print(f"[!] 未知のモード: {mode}")
        return make_radius_response(3, req_id, req_auth)

def ensure_test_cert(cert_file="test_cert.pem", key_file="test_key.pem"):
    if not os.path.exists(cert_file) or not os.path.exists(key_file):
        print(f"[*] テスト証明書が見つからないため自動生成します: {cert_file}, {key_file}")
        cli_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "RadiusTest.exe")
        if os.path.exists(cli_path):
            subprocess.run([cli_path, "-gencert", cert_file, key_file], check=True)
        else:
            subprocess.run(["dotnet", "run", "--", "-gencert", cert_file, key_file], check=True)

def run_udp_server(port, mode, single_shot=False):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("0.0.0.0", port))
    print(f"[+] RADIUS/UDP 模擬サーバー起動: 0.0.0.0:{port} (モード: {mode})")
    sys.stdout.flush()

    try:
        while True:
            data, addr = sock.recvfrom(4096)
            resp = generate_response(mode, data)
            if resp:
                sock.sendto(resp, addr)
                print(f"[+] クライアント {addr} へ応答送信 ({len(resp)} バイト)")
                sys.stdout.flush()
            if single_shot:
                break
    except KeyboardInterrupt:
        print("\n[-] サーバー停止")
    finally:
        sock.close()

def run_radsec_server(port, mode, cert_file="test_cert.pem", key_file="test_key.pem", single_shot=False):
    ensure_test_cert(cert_file, key_file)

    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(certfile=cert_file, keyfile=key_file)
    context.minimum_version = ssl.TLSVersion.TLSv1_2

    raw_sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    raw_sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    raw_sock.bind(("0.0.0.0", port))
    raw_sock.listen(5)
    print(f"[+] RadSec (TLS) 模擬サーバー起動: 0.0.0.0:{port} (モード: {mode})")
    sys.stdout.flush()

    try:
        while True:
            client_sock, addr = raw_sock.accept()
            try:
                with context.wrap_socket(client_sock, server_side=True) as tls_conn:
                    print(f"[+] RadSec TLS ハンドシェイク成功: {addr} (プロトコル: {tls_conn.version()}, 暗号: {tls_conn.cipher()[0]})")
                    sys.stdout.flush()

                    hdr = b""
                    while len(hdr) < 4:
                        chunk = tls_conn.recv(4 - len(hdr))
                        if not chunk: break
                        hdr += chunk

                    if len(hdr) == 4:
                        pkt_len = struct.unpack("!H", hdr[2:4])[0]
                        body = b""
                        while len(body) < pkt_len - 4:
                            chunk = tls_conn.recv(pkt_len - 4 - len(body))
                            if not chunk: break
                            body += chunk

                        req_data = hdr + body
                        resp = generate_response(mode, req_data)
                        if resp:
                            tls_conn.sendall(resp)
                            print(f"[+] RadSec 応答送信 ({len(resp)} バイト)")
                            sys.stdout.flush()
            except Exception as ex:
                print(f"[!] RadSec 接続エラー ({addr}): {ex}")
                sys.stdout.flush()

            if single_shot:
                break
    except KeyboardInterrupt:
        print("\n[-] RadSec サーバー停止")
    finally:
        raw_sock.close()

def run_server(port, mode, single_shot=False):
    run_udp_server(port, mode, single_shot)

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="RADIUS / RadSec 模擬サーバー")
    parser.add_argument("--port", type=int, default=None, help="待受ポート (既定: UDP=1812, RadSec=2083)")
    parser.add_argument("--mode", type=str, default="valid_accept", help="応答モード")
    parser.add_argument("--radsec", action="store_true", help="RadSec (TLS/TCP) モードで起動")
    parser.add_argument("--cert", type=str, default="test_cert.pem", help="証明書ファイル")
    parser.add_argument("--key", type=str, default="test_key.pem", help="秘密鍵ファイル")
    parser.add_argument("--single", action="store_true", help="1回応答後に終了")
    args = parser.parse_args()

    port = args.port if args.port is not None else (2083 if args.radsec else 1812)
    if args.radsec:
        run_radsec_server(port, args.mode, args.cert, args.key, args.single)
    else:
        run_udp_server(port, args.mode, args.single)
