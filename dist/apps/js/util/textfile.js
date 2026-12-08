/* ==========================================================================
   textfile.js —— 判断"未知扩展名"的文件是不是文本
   --------------------------------------------------------------------------
   扩展名注册表（preview.js 的 TEXT_EXT / TEXT_NAMES）只覆盖已知类型；
   剩下没有登记的文件在这里按内容嗅探，避免把可读的文本误判为二进制：

   1. BOM（UTF-8 / UTF-16LE / UTF-16BE）直接认定为文本；
   2. 样本里出现 NUL，或不可打印控制字符超过 2%，判为二进制；
   3. 样本能按 UTF-8 解码（替换字符比例 < 1%）→ 文本（utf-8）；
   4. 否则能按 GB18030 解码 → 文本（gb18030，兼容 GBK/GB2312）；
   5. 都不满足 → 二进制。

   只读取前 4 KB 做判定，真正的解码在 read() 里一次完成。
   ========================================================================== */

(function () {
    'use strict';

    /** 嗅探时最多看的字节数。 */
    const SAMPLE_SIZE = 4096;

    /** 不可打印控制字符的容忍比例（ANSI 日志、进度条会产生少量）。 */
    const CONTROL_RATIO = 0.02;

    /** 解码后 U+FFFD 的容忍比例。 */
    const REPLACEMENT_RATIO = 0.01;

    const BOMS = [
        { bytes: [0xEF, 0xBB, 0xBF], encoding: 'utf-8' },
        { bytes: [0xFF, 0xFE], encoding: 'utf-16le' },
        { bytes: [0xFE, 0xFF], encoding: 'utf-16be' }
    ];

    /** ArrayBuffer / TypedArray / 普通数组统一成 Uint8Array。 */
    function toBytes(input) {
        if (input instanceof Uint8Array) {
            return input;
        }

        if (input instanceof ArrayBuffer) {
            return new Uint8Array(input);
        }

        if (input && input.buffer instanceof ArrayBuffer) {
            return new Uint8Array(input.buffer, input.byteOffset, input.byteLength);
        }

        return new Uint8Array(0);
    }

    function startsWith(bytes, prefix) {
        if (bytes.length < prefix.length) {
            return false;
        }

        for (let i = 0; i < prefix.length; i++) {
            if (bytes[i] !== prefix[i]) {
                return false;
            }
        }

        return true;
    }

    function detectBom(bytes) {
        for (let i = 0; i < BOMS.length; i++) {
            if (startsWith(bytes, BOMS[i].bytes)) {
                return BOMS[i].encoding;
            }
        }

        return null;
    }

    /** NUL 直接判二进制；控制字符比例过高也判二进制。 */
    function looksBinary(sample) {
        if (sample.length === 0) {
            return false;
        }

        let control = 0;

        for (let i = 0; i < sample.length; i++) {
            const b = sample[i];

            if (b === 0x00) {
                return true;
            }

            if (b === 0x7F || b < 0x09 || (b > 0x0D && b < 0x20)) {
                control++;
            }
        }

        return control / sample.length > CONTROL_RATIO;
    }

    /** 按指定编码解码，返回替换字符（U+FFFD）的比例；浏览器不支持该编码时返回 1。 */
    function replacementRatio(sample, encoding) {
        let text = '';

        try {
            text = new TextDecoder(encoding).decode(sample);
        } catch (error) {
            return 1;
        }

        if (text.length === 0) {
            return 0;
        }

        let bad = 0;

        for (let i = 0; i < text.length; i++) {
            if (text.charCodeAt(i) === 0xFFFD) {
                bad++;
            }
        }

        return bad / text.length;
    }

    /**
     * 嗅探文件内容是否为文本。
     * @param {ArrayBuffer|Uint8Array} input 文件字节。
     * @returns {{text: boolean, encoding: string|null}} 编码为 utf-8 / utf-16le / utf-16be / gb18030。
     */
    function probe(input) {
        const bytes = toBytes(input);

        if (bytes.length === 0) {
            return { text: true, encoding: 'utf-8' };
        }

        const bom = detectBom(bytes);

        if (bom) {
            return { text: true, encoding: bom };
        }

        const sample = bytes.subarray(0, Math.min(bytes.length, SAMPLE_SIZE));

        if (looksBinary(sample)) {
            return { text: false, encoding: null };
        }

        if (replacementRatio(sample, 'utf-8') <= REPLACEMENT_RATIO) {
            return { text: true, encoding: 'utf-8' };
        }

        if (replacementRatio(sample, 'gb18030') <= REPLACEMENT_RATIO) {
            return { text: true, encoding: 'gb18030' };
        }

        return { text: false, encoding: null };
    }

    /**
     * 嗅探并解码。非文本返回 null。
     * @param {ArrayBuffer|Uint8Array} input 文件字节。
     * @returns {{text: string, encoding: string}|null}
     */
    function read(input) {
        const bytes = toBytes(input);
        const info = probe(bytes);

        if (!info.text) {
            return null;
        }

        let text = '';

        try {
            text = new TextDecoder(info.encoding).decode(bytes);
        } catch (error) {
            text = new TextDecoder('utf-8').decode(bytes);
        }

        return { text: text, encoding: info.encoding };
    }

    window.HarnessTextFile = {
        probe: probe,
        read: read
    };
})();
