/* ==========================================================================
   binary.js —— 二进制文件的十六进制展示工具
   --------------------------------------------------------------------------
   给「无法识别、也不是文本」的文件一个可读的兜底视图：按 16 字节一行输出
   偏移、十六进制与 ASCII（不可打印字节显示为 `.`），并识别常见的文件签名。

   这里只做纯粹的字节处理，不碰 DOM，方便单独测试：
   - dump(bytes, from, to)   → 十六进制文本（hexdump -C 风格）
   - signature(bytes)        → 常见格式的说明文字，识别不了返回 null
   - parseOffset(text)       → "0x1a00" / "6a" / "1024" 转成数字偏移
   ========================================================================== */

(function () {
    'use strict';

    /** 每行展示的字节数（与 hexdump -C 一致）。 */
    const COLUMNS = 16;

    /** 一页展示的字节数；4 KB 约 256 行，滚动与翻页都比较轻。 */
    const PAGE_BYTES = 4096;

    const HEX = '0123456789abcdef';

    /** 常见文件头。只用于给查看器一个说明，不参与任何安全判断。 */
    const SIGNATURES = [
        { bytes: [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], label: 'PNG 图片' },
        { bytes: [0xFF, 0xD8, 0xFF], label: 'JPEG 图片' },
        { bytes: [0x47, 0x49, 0x46, 0x38], label: 'GIF 图片' },
        { bytes: [0x52, 0x49, 0x46, 0x46], label: 'RIFF 容器（WebP / WAV / AVI）' },
        { bytes: [0x25, 0x50, 0x44, 0x46], label: 'PDF 文档' },
        { bytes: [0x50, 0x4B, 0x03, 0x04], label: 'ZIP 容器（Office / JAR / APK）' },
        { bytes: [0x1F, 0x8B], label: 'GZIP 压缩包' },
        { bytes: [0x42, 0x5A, 0x68], label: 'BZIP2 压缩包' },
        { bytes: [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C], label: '7-Zip 压缩包' },
        { bytes: [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07], label: 'RAR 压缩包' },
        { bytes: [0x7F, 0x45, 0x4C, 0x46], label: 'ELF 可执行文件' },
        { bytes: [0x4D, 0x5A], label: 'Windows PE / DOS 可执行文件' },
        { bytes: [0x00, 0x61, 0x73, 0x6D], label: 'WebAssembly 模块' },
        { bytes: [0xCA, 0xFE, 0xBA, 0xBE], label: 'Java class 文件' },
        { bytes: [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1], label: '旧版 Office / OLE 复合文档' },
        { bytes: [0x53, 0x51, 0x4C, 0x69, 0x74, 0x65, 0x20, 0x66, 0x6F, 0x72, 0x6D, 0x61, 0x74, 0x20, 0x33, 0x00], label: 'SQLite 数据库' },
        { bytes: [0x4F, 0x67, 0x67, 0x53], label: 'OGG 媒体文件' },
        { bytes: [0x66, 0x4C, 0x61, 0x43], label: 'FLAC 音频' },
        { bytes: [0x49, 0x44, 0x33], label: 'MP3 音频（ID3）' }
    ];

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

    function padOffset(offset) {
        let text = offset.toString(16);

        while (text.length < 8) {
            text = '0' + text;
        }

        return text;
    }

    /**
     * 输出 [from, to) 区间的十六进制文本。
     * @param {ArrayBuffer|Uint8Array} input 文件字节。
     * @param {number} from 起始偏移（含）。
     * @param {number} to   结束偏移（不含）；缺省为文件末尾。
     * @returns {string}
     */
    function dump(input, from, to) {
        const bytes = toBytes(input);
        const start = Math.max(0, Math.min(typeof from === 'number' ? from : 0, bytes.length));
        const end = Math.max(start, Math.min(typeof to === 'number' ? to : bytes.length, bytes.length));
        const lines = [];

        for (let offset = start; offset < end; offset += COLUMNS) {
            const hex = [];
            const ascii = [];

            for (let i = 0; i < COLUMNS; i++) {
                const index = offset + i;

                if (index >= end) {
                    hex.push('  ');
                    ascii.push(' ');
                    continue;
                }

                const value = bytes[index];

                hex.push(HEX[value >> 4] + HEX[value & 0x0F]);
                ascii.push(value >= 0x20 && value <= 0x7E ? String.fromCharCode(value) : '.');
            }

            lines.push(padOffset(offset) + '  ' + hex.slice(0, 8).join(' ') + '  ' +
                hex.slice(8).join(' ') + '  |' + ascii.join('') + '|');
        }

        return lines.join('\n');
    }

    /** 识别常见文件头；识别不了返回 null。 */
    function signature(input) {
        const bytes = toBytes(input);

        for (let i = 0; i < SIGNATURES.length; i++) {
            if (startsWith(bytes, SIGNATURES[i].bytes)) {
                return SIGNATURES[i].label;
            }
        }

        return null;
    }

    /**
     * 解析用户输入的偏移。支持 `0x1A00`、`1a00`（含字母按十六进制）与纯数字（十进制）。
     * 非法输入返回 null。
     */
    function parseOffset(text) {
        let value = String(text === undefined || text === null ? '' : text).trim();

        if (!value) {
            return null;
        }

        let radix = 10;

        if (/^0x/i.test(value)) {
            radix = 16;
            value = value.substring(2);
        } else if (/^[0-9a-f]+$/i.test(value) && /[a-f]/i.test(value)) {
            radix = 16;
        }

        if (!value) {
            return null;
        }

        const parsed = parseInt(value, radix);

        return isNaN(parsed) || parsed < 0 ? null : parsed;
    }

    window.HarnessBinary = {
        columns: COLUMNS,
        pageBytes: PAGE_BYTES,
        dump: dump,
        signature: signature,
        parseOffset: parseOffset
    };
})();
