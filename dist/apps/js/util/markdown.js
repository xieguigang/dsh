/* ==========================================================================
   markdown.js —— 轻量、无依赖、默认安全的 Markdown 渲染
   --------------------------------------------------------------------------
   支持：围栏代码块、ATX 标题、水平线、引用、有序/无序列表、表格、
        行内代码、粗体、斜体、删除线、链接、图片。

   所有文本先做 HTML 转义再套标签，因此模型输出里的 <script> 只会显示成文本。
   ========================================================================== */

(function () {
    'use strict';

    const ESCAPE = window.HarnessDom ? window.HarnessDom.escapeHtml : function (v) { return String(v); };

    /** ![alt](src "title")：src 不含空白与右括号，title 可省略。文本此时已经过 HTML 转义。 */
    const IMAGE = /!\[([^\]]*)\]\(\s*([^)\s]+)(?:\s+(&quot;.*?&quot;|'[^']*'))?\s*\)/g;

    /**
     * 把图片语法交给调用方解析成可访问的地址。
     * 没有解析器、或解析器返回空时保留原文，避免把不认识的图片吞掉。
     */
    function renderImages(html, resolve) {
        if (typeof resolve !== 'function') {
            return html;
        }

        return html.replace(IMAGE, function (match, alt, src, title) {
            const url = resolve(src);

            if (!url) {
                return match;
            }

            let tag = '<img src="' + url + '" alt="' + alt + '"';

            if (title) {
                tag += ' title="' + title.replace(/^(&quot;|')|(&quot;|')$/g, '') + '"';
            }

            return tag + ' />';
        });
    }

    function renderInline(text, options) {
        const codes = [];

        let out = ESCAPE(text === undefined || text === null ? '' : text)
            .replace(/`([^`\n]+)`/g, function (match, code) {
                codes.push(code);
                return '\u0000' + (codes.length - 1) + '\u0000';
            });

        out = out
            .replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>')
            .replace(/__([^_]+)__/g, '<strong>$1</strong>')
            .replace(/(^|[^*])\*([^*\n]+)\*/g, '$1<em>$2</em>')
            .replace(/~~([^~]+)~~/g, '<del>$1</del>');

        out = renderImages(out, options && options.images);

        out = out.replace(/\[([^\]]+)\]\((https?:\/\/[^\s)]+)\)/g,
                '<a href="$2" target="_blank" rel="noreferrer">$1</a>');

        out = out.replace(/\u0000(\d+)\u0000/g, function (match, index) {
            return '<code>' + codes[Number(index)] + '</code>';
        });

        return out;
    }

    function isTableSeparator(line) {
        return /^\s*\|?[\s:\-|]+\|[\s:\-|]*$/.test(line) && line.indexOf('-') >= 0;
    }

    function splitRow(line) {
        return line.replace(/^\s*\|/, '').replace(/\|\s*$/, '').split('|').map(function (cell) {
            return cell.trim();
        });
    }

    function render(source, options) {
        const text = String(source === undefined || source === null ? '' : source).replace(/\r\n/g, '\n').replace(/\r/g, '\n');
        const lines = text.split('\n');
        const html = [];

        let index = 0;

        while (index < lines.length) {
            const line = lines[index];

            // 围栏代码块
            const fence = line.match(/^\s*```([\w+-]*)\s*$/);
            if (fence) {
                const language = fence[1] || '';
                const buffer = [];
                index += 1;

                while (index < lines.length && !/^\s*```\s*$/.test(lines[index])) {
                    buffer.push(lines[index]);
                    index += 1;
                }

                index += 1; // 跳过收尾的 ```

                html.push('<pre><code' + (language ? ' class="language-' + ESCAPE(language) + '"' : '') + '>'
                    + ESCAPE(buffer.join('\n')) + '</code></pre>');
                continue;
            }

            if (/^\s*$/.test(line)) {
                index += 1;
                continue;
            }

            // 标题
            const heading = line.match(/^(#{1,6})\s+(.*)$/);
            if (heading) {
                const level = Math.min(heading[1].length + 1, 6);
                html.push('<h' + level + '>' + renderInline(heading[2].replace(/\s+#+\s*$/, ''), options) + '</h' + level + '>');
                index += 1;
                continue;
            }

            // 水平线
            if (/^\s*([-*_])(\s*\1){2,}\s*$/.test(line)) {
                html.push('<hr />');
                index += 1;
                continue;
            }

            // 引用
            if (/^\s*>\s?/.test(line)) {
                const buffer = [];

                while (index < lines.length && /^\s*>\s?/.test(lines[index])) {
                    buffer.push(lines[index].replace(/^\s*>\s?/, ''));
                    index += 1;
                }

                html.push('<blockquote>' + render(buffer.join('\n'), options) + '</blockquote>');
                continue;
            }

            // 表格
            if (line.indexOf('|') >= 0 && index + 1 < lines.length && isTableSeparator(lines[index + 1])) {
                const header = splitRow(line);
                index += 2;

                const rows = [];

                while (index < lines.length && lines[index].indexOf('|') >= 0 && !/^\s*$/.test(lines[index])) {
                    rows.push(splitRow(lines[index]));
                    index += 1;
                }

                let table = '<table><thead><tr>';

                header.forEach(function (cell) {
                    table += '<th>' + renderInline(cell, options) + '</th>';
                });

                table += '</tr></thead><tbody>';

                rows.forEach(function (row) {
                    table += '<tr>';

                    for (let i = 0; i < header.length; i += 1) {
                        table += '<td>' + renderInline(row[i] === undefined ? '' : row[i], options) + '</td>';
                    }

                    table += '</tr>';
                });

                table += '</tbody></table>';
                html.push(table);
                continue;
            }

            // 列表（支持一层缩进）
            const listItem = line.match(/^(\s*)([-*+]|\d+\.)\s+(.*)$/);
            if (listItem) {
                const ordered = /\d/.test(listItem[2]);
                const format = ordered ? 'ol' : 'ul';
                const items = [];

                while (index < lines.length) {
                    const item = lines[index].match(/^(\s*)([-*+]|\d+\.)\s+(.*)$/);

                    if (!item) {
                        break;
                    }

                    items.push(item[3]);
                    index += 1;
                }

                html.push('<' + format + '>');

                items.forEach(function (item) {
                    html.push('<li>' + renderInline(item, options) + '</li>');
                });

                html.push('</' + format + '>');
                continue;
            }

            // 段落
            const paragraph = [];

            while (index < lines.length &&
                   !/^\s*$/.test(lines[index]) &&
                   !/^\s*```/.test(lines[index]) &&
                   !/^(#{1,6})\s+/.test(lines[index]) &&
                   !/^\s*>\s?/.test(lines[index]) &&
                   !/^\s*([-*+]|\d+\.)\s+/.test(lines[index]) &&
                   !/^\s*([-*_])(\s*\1){2,}\s*$/.test(lines[index])) {

                paragraph.push(lines[index]);
                index += 1;
            }

            if (paragraph.length === 0) {
                index += 1;
                continue;
            }

            html.push('<p>' + paragraph.map(function (line) { return renderInline(line, options); }).join('<br />') + '</p>');
        }

        return html.join('\n');
    }

    window.HarnessMarkdown = { render: render };
})();
