/* StudyLock 静态网页共用的小工具。
 *
 * 这里只做三件事：把码拆开/拼起来、把 ECDSA 密钥导出成 PEM、生成签名。
 * 没有任何网络请求，没有任何第三方脚本：密钥从头到尾只留在浏览器里。
 *
 * 与 C# 端（StudyLock.Core/Security/ForcedModeCodecs.cs）的约定：
 *   邀请码   SLI1.<base64url(JSON Invitation)>                  —— 无签名
 *   确认码   SLC1.<payload>.<base64url(raw r||s 签名)>            —— 签名文本 "SLC1.<payload>"
 *   任务码   SLT1.<payload>.<signature>                          —— 签名文本 "SLT1.<payload>"
 *   应答码   SLU1.<base64url(挑战码)>.<signature>                 —— 签名文本是规范化后的挑战码本身
 *   解锁码   SLK1.<payload>.<signature>                          —— 一次性解锁码
 *   解除码   SLD1.<payload>.<signature>                          —— 解除某一位监督人/发布人
 * JSON 一律 camelCase；WebCrypto 的 ECDSA 签名是 P1363（r||s，64 字节），
 * .NET 侧已经兼容裸签名，所以这里不需要手写 ASN.1。
 */
(() => {
  'use strict';

  const encoder = new TextEncoder();
  const decoder = new TextDecoder();

  function b64urlEncodeBytes(bytes) {
    let binary = '';
    for (const b of bytes) {
      binary += String.fromCharCode(b);
    }
    return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  }

  function b64urlDecodeBytes(text) {
    if (!text) {
      throw new Error('空的编码内容');
    }
    const normalized = text.replace(/-/g, '+').replace(/_/g, '/');
    const padded = normalized + '='.repeat((4 - (normalized.length % 4)) % 4);
    const binary = atob(padded);
    const out = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) {
      out[i] = binary.charCodeAt(i);
    }
    return out;
  }

  const b64urlEncodeText = (text) => b64urlEncodeBytes(encoder.encode(text));
  const b64urlDecodeText = (text) => decoder.decode(b64urlDecodeBytes(text));
  const b64urlEncodeJson = (obj) => b64urlEncodeBytes(encoder.encode(JSON.stringify(obj)));
  const b64urlDecodeJson = (text) => JSON.parse(b64urlDecodeText(text));

  /** 去掉用户从聊天软件粘来的空白，按点切开；段数不对就返回 null。 */
  function splitCode(code, expectedParts) {
    if (!code) {
      return null;
    }
    const parts = code.replace(/\s+/g, '').split('.');
    return parts.length === expectedParts ? parts : null;
  }

  function hasPrefix(parts, prefix) {
    return !!parts && parts[0].toUpperCase() === prefix;
  }

  /**
   * 从整段聊天文本或 "studylock://invite?code=..." 链接里取出码本身。
   * 手抄场景下用户经常直接粘贴整条链接，这里统一容错。
   */
  function extractCode(text, prefix) {
    let raw = (text || '').trim();
    const marker = raw.toLowerCase().indexOf('code=');
    if (marker >= 0) {
      raw = raw.slice(marker + 5);
      const end = raw.search(/[&#\s]/);
      if (end >= 0) {
        raw = raw.slice(0, end);
      }
      try {
        raw = decodeURIComponent(raw);
      } catch (e) {
        // 保留原文，交给下面的正则再试。
      }
    }
    const pattern = new RegExp((prefix || '(?:SLT1|SLI1|SLC1|SLU1|SLK1|SLD1)') + '\\.[A-Za-z0-9_.-]+');
    const match = raw.match(pattern);
    return match ? match[0] : raw.replace(/\s+/g, '');
  }
  /** 与 ChallengeCodec.Normalize 对齐：去空白与各种破折号/竖线，再转大写。 */
  function normalizeChallenge(code) {
    return (code || '')
      .replace(/[\s\-—–|\u3000\u00A0]/g, '')
      .toUpperCase();
  }

  function pemFromDer(der, label) {
    const b64 = btoa(String.fromCharCode(...der));
    const lines = b64.match(/.{1,64}/g) || [];
    return `-----BEGIN ${label}-----\n${lines.join('\n')}\n-----END ${label}-----\n`;
  }

  function derFromPem(pem) {
    const text = (pem || '').trim();
    if (!text.includes('-----BEGIN')) {
      throw new Error('这不是 PEM 格式的密钥：缺少 -----BEGIN 行。');
    }
    const body = text
      .replace(/-----BEGIN [^-]+-----/, '')
      .replace(/-----END [^-]+-----/, '')
      .replace(/\s+/g, '');
    const binary = atob(body);
    const out = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) {
      out[i] = binary.charCodeAt(i);
    }
    return out;
  }

  async function generateKeypair() {
    const pair = await crypto.subtle.generateKey(
      { name: 'ECDSA', namedCurve: 'P-256' },
      true,
      ['sign', 'verify']);
    const spki = new Uint8Array(await crypto.subtle.exportKey('spki', pair.publicKey));
    const pkcs8 = new Uint8Array(await crypto.subtle.exportKey('pkcs8', pair.privateKey));
    return {
      privateKey: pair.privateKey,
      publicKey: pair.publicKey,
      publicPem: pemFromDer(spki, 'PUBLIC KEY'),
      privatePem: pemFromDer(pkcs8, 'PRIVATE KEY'),
    };
  }

  async function importPrivateKey(privatePem) {
    const der = derFromPem(privatePem);
    return crypto.subtle.importKey(
      'pkcs8',
      der,
      { name: 'ECDSA', namedCurve: 'P-256' },
      false,
      ['sign']);
  }

  async function signText(privateKey, text) {
    const signature = await crypto.subtle.sign(
      { name: 'ECDSA', hash: 'SHA-256' },
      privateKey,
      encoder.encode(text));
    return b64urlEncodeBytes(new Uint8Array(signature));
  }

  /** 公钥指纹：SHA-256(SPKI) 前 16 位十六进制，与 C# 端 EcdsaKeys.Fingerprint 一致。 */
  async function fingerprint(publicPem) {
    const der = derFromPem(publicPem);
    const digest = await crypto.subtle.digest('SHA-256', der);
    return [...new Uint8Array(digest)]
      .slice(0, 8)
      .map((b) => b.toString(16).padStart(2, '0'))
      .join('')
      .toUpperCase();
  }

  function downloadText(fileName, text) {
    const blob = new Blob([text], { type: 'text/plain;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  async function copyText(text) {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return true;
    }
    const area = document.createElement('textarea');
    area.value = text;
    area.style.position = 'fixed';
    area.style.opacity = '0';
    document.body.appendChild(area);
    area.select();
    const ok = document.execCommand('copy');
    area.remove();
    return ok;
  }

  /** datetime-local 的值（无时区）转成带本地偏移的 ISO 字符串。 */
  function isoWithOffset(localValue) {
    if (!localValue) {
      return null;
    }
    const date = new Date(localValue);
    if (Number.isNaN(date.getTime())) {
      return null;
    }
    const pad = (n) => String(n).padStart(2, '0');
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}` +
      `T${pad(date.getHours())}:${pad(date.getMinutes())}:00` + offsetOf(date);
  }

  function offsetOf(date) {
    const minutes = -date.getTimezoneOffset();
    const sign = minutes >= 0 ? '+' : '-';
    const abs = Math.abs(minutes);
    return `${sign}${String(Math.floor(abs / 60)).padStart(2, '0')}:${String(abs % 60).padStart(2, '0')}`;
  }

  function setStatus(element, message, kind) {
    if (!element) {
      return;
    }
    element.textContent = message || '';
    element.className = 'status ' + (kind || 'muted');
    element.hidden = !message;
  }

  function show(element, visible) {
    if (element) {
      element.hidden = !visible;
    }
  }

  /** 邀请码 → Invitation 对象（字段名与 C# 模型一致）。 */
  function parseInvite(code) {
    const parts = splitCode(code, 2);
    if (!hasPrefix(parts, 'SLI1')) {
      throw new Error('邀请码格式不对：应当以 SLI1. 开头。');
    }
    return b64urlDecodeJson(parts[1]);
  }

  /** 挑战码 → 会话短码 / 过期时间，给解锁页显示用。 */
  function parseChallenge(code) {
    const normalized = normalizeChallenge(code);
    const match = /^SL1\.([0-9A-F]{8})\.([A-Z0-9]+)\.(\d{1,12})$/.exec(normalized);
    if (!match) {
      throw new Error('挑战码格式不对：应当是 SL1.XXXXXXXX.YYYY.时间戳 这样的三段（点后面是时间戳）。');
    }
    return {
      normalized,
      sessionShort: match[1],
      nonce: match[2],
      issuedUnix: Number(match[3]),
      issuedAt: new Date(Number(match[3]) * 1000),
    };
  }

  async function makeConfirmation(invite, name, publicPem) {
    const confirmation = {
      inviteId: invite.inviteId,
      device: invite.device,
      nonce: invite.nonce,
      role: invite.role,
      name: (name || invite.name || '').trim(),
      publicKeyPem: publicPem,
      issuedUtc: new Date().toISOString(),
    };
    return confirmation;
  }

  window.SL = {
    b64urlEncodeBytes,
    b64urlDecodeBytes,
    b64urlEncodeText,
    b64urlDecodeText,
    b64urlEncodeJson,
    b64urlDecodeJson,
    splitCode,
    extractCode,
    hasPrefix,
    normalizeChallenge,
    pemFromDer,
    derFromPem,
    generateKeypair,
    importPrivateKey,
    signText,
    fingerprint,
    downloadText,
    copyText,
    isoWithOffset,
    setStatus,
    show,
    parseInvite,
    parseChallenge,
    makeConfirmation,
  };
})();