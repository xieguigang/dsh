/* ==========================================================================
   preview.js —— 按扩展名分派的文件预览器
   --------------------------------------------------------------------------
   所有内容都来自宿主路由 `/__file/<相对路径>`：
   - 文本、markdown、csv、html 直接 fetch 文本；
   - 图片、PDF 交给浏览器自己渲染（PDF 用 WebView2 内置查看器）；
   - xlsx / docx / pptx 首次打开时才按需加载 vendor 下的渲染库，由库画出真实版面。
   文本一律走 textContent（不注入 HTML）；只有可信渲染器（markdown / docx-preview /
   excel-preview / pptx-preview）的输出才允许进 innerHTML。
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;
    const MD = window.HarnessMarkdown;
    const Vendor = window.HarnessPreviewVendor;

    const MAX_TEXT_BYTES = 2 * 1024 * 1024;
    const MAX_TEXT_LINES = 4000;
    const MAX_TABLE_ROWS = 500;
    const MAX_TABLE_COLS = 40;

    /** 与宿主 AppResourceServer.MaxWorkspaceFileBytes 一致：再大的文件不会下发，无法在页面内读取。 */
    const MAX_BINARY_BYTES = 32 * 1024 * 1024;

    const SHEET_EXT = ['.xlsx', '.xlsm'];
    const SHEET_LEGACY_EXT = ['.xls', '.ods'];
    const IMAGE_EXT = ['.png', '.jpg', '.jpeg', '.gif', '.webp', '.bmp', '.ico'];
    const TEXT_EXT = ['.txt', '.log', '.json', '.yaml', '.yml', '.xml', '.ini', '.cfg', '.conf',
        '.vb', '.vbs', '.cs', '.js', '.mjs', '.cjs', '.jsx', '.ts', '.tsx', '.py', '.ps1', '.psm1',
        '.sh', '.bash', '.zsh', '.bat', '.cmd', '.r', '.rb', '.go', '.rs', '.java', '.sql', '.css',
        '.scss', '.less', '.toml', '.env', '.gitignore', '.c', '.h', '.cc', '.cpp', '.cxx', '.hpp',
        '.kt', '.swift', '.scala', '.dart', '.xaml', '.xsd', '.xsl', '.properties',
        // Visual Studio / MSBuild：统一按 XML 源码预览
        '.slnx', '.vbproj', '.csproj', '.fsproj', '.vcxproj', '.vcproj', '.props', '.targets',
        '.nuspec', '.config', '.resx', '.user', '.filters', '.ruleset',
        // 纯文本的工程与仓库元数据
        '.sln', '.rproj', '.gitmodules', '.gitattributes', '.editorconfig'];

    /** 没有扩展名（或点开头）的约定文件名，按文本预览。 */
    const TEXT_NAMES = [
        // R 包与常见项目元数据
        'namespace', 'description', 'license', 'licence', 'copying', 'notice',
        'authors', 'contributors', 'codeowners', 'md5',
        'readme', 'changelog', 'changes', 'news', 'version', 'todo', 'install',
        // 构建脚本
        'makefile', 'dockerfile', 'rakefile', 'gemfile', 'vagrantfile', 'procfile',
        // git / 编辑器约定文件
        '.gitignore', '.gitmodules', '.gitattributes', '.gitkeep', '.mailmap',
        '.npmignore', '.dockerignore', '.editorconfig', '.rbuildignore', '.rprofile',
        '.renviron', '.prettierrc', '.eslintrc', '.babelrc', '.npmrc', '.yarnrc'
    ];

    // ==================================================================
    // 入口
    // ==================================================================

    function open(host, entry) {
        releasePreviewers();
        D.clear(host);

        const ext = (entry.ext || extOf(entry.name) || '').toLowerCase();

        if (IMAGE_EXT.indexOf(ext) >= 0) {
            return renderImage(host, entry);
        }

        if (ext === '.pdf') {
            return renderPdf(host, entry);
        }

        if (ext === '.md' || ext === '.markdown') {
            return renderMarkdown(host, entry);
        }

        if (SHEET_EXT.indexOf(ext) >= 0) {
            return renderSheet(host, entry);
        }

        if (SHEET_LEGACY_EXT.indexOf(ext) >= 0) {
            return renderSheetLegacy(host, entry);
        }

        if (ext === '.docx') {
            return renderDocx(host, entry);
        }

        if (ext === '.pptx') {
            return renderPptx(host, entry);
        }

        if (ext === '.html' || ext === '.htm') {
            return renderHtml(host, entry);
        }

        if (ext === '.csv' || ext === '.tsv') {
            return renderDelimited(host, entry, ext);
        }

        if (TEXT_EXT.indexOf(ext) >= 0 || isTextName(entry)) {
            return renderText(host, entry, ext);
        }

        if (ext === '.doc' || ext === '.ppt') {
            return renderUnsupported(host, entry, '旧版二进制 Office 格式没有内置预览器');
        }

        return renderUnknown(host, entry);
    }

    /** 约定文件名（LICENSE / NAMESPACE / Makefile…）即使没有扩展名也按文本预览。 */
    function isTextName(entry) {
        return TEXT_NAMES.indexOf(String(entry.name || '').toLowerCase()) >= 0;
    }

    // ==================================================================
    // 文本 / markdown / 表格
    // ==================================================================

    function renderText(host, entry, ext) {
        note(host, '正在读取…');

        if ((entry.size || 0) > MAX_TEXT_BYTES) {
            return renderUnsupported(host, entry, '文件超过 2 MB，不在页面内展开');
        }

        fetchText(entry.path).then(function (text) {
            D.clear(host);
            appendLines(host, ext === '.json' ? prettyJson(text) : text, ext);
        }).catch(function (error) {
            fail(host, entry, error);
        });
    }

    /** 代码 / 文本预览：左侧行号槽 + 右侧高亮正文，代码区铺满预览高度。 */
    function appendLines(host, text, ext) {
        const lines = String(text).split(/\r\n|\r|\n/);

        // 文件以换行结尾时 split 会多出一个空元素，它不是真正的一行
        if (lines.length > 1 && lines[lines.length - 1] === '') {
            lines.pop();
        }

        const kept = lines.slice(0, MAX_TEXT_LINES);
        const numbers = [];

        for (let i = 1; i <= kept.length; i++) {
            numbers.push(i);
        }

        host.appendChild(el('div', { class: 'code-view' }, [
            el('pre', { class: 'code-gutter', text: numbers.join('\n') }),
            el('pre', { class: 'code-body', html: highlightCode(kept.join('\n'), ext) })
        ]));

        const notes = ['共 ' + lines.length + ' 行'];

        if (lines.length > kept.length) {
            notes.push('只显示前 ' + MAX_TEXT_LINES + ' 行，完整内容请用系统程序打开');
        }

        host.appendChild(el('p', { class: 'preview-note code-stats', text: notes.join(' · ') }));
    }

    function highlightCode(text, ext) {
        if (window.HarnessHighlight) {
            return window.HarnessHighlight.highlight(text, ext);
        }

        return String(text)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;');
    }

    /**
     * 未登记的扩展名：先按内容判断是不是文本（BOM / 控制字符 / UTF-8 / GB18030），
     * 是文本就用和 .txt 相同的代码视图展示，否则维持「无法在页面内预览」。
     */
    function renderUnknown(host, entry) {
        if ((entry.size || 0) > MAX_TEXT_BYTES) {
            return renderBinaryOffer(host, entry, '文件超过 2 MB，未做内容识别');
        }

        note(host, '正在识别文件内容…');

        fetchBuffer(entry.path).then(function (buffer) {
            const decoded = window.HarnessTextFile ? window.HarnessTextFile.read(buffer) : null;

            if (!decoded) {
                return renderBinaryOffer(host, entry, '按内容判断这是二进制文件');
            }

            D.clear(host);
            appendLines(host, decoded.text, entry.ext || extOf(entry.name));
        }).catch(function (error) {
            fail(host, entry, error);
        });
    }

    /**
     * 二进制兜底：给一个「以十六进制查看」入口，而不是只提示无法预览。
     * 超过宿主下发上限（32 MB）时只保留「用系统程序打开」。
     */
    function renderBinaryOffer(host, entry, reason) {
        D.clear(host);

        const size = entry.size || 0;
        const available = size <= MAX_BINARY_BYTES;
        const actions = [];

        if (available) {
            actions.push(el('button', {
                class: 'btn btn-primary',
                text: '以十六进制查看',
                onclick: function () { renderBinaryView(host, entry); }
            }));
        }

        actions.push(el('button', {
            class: 'btn',
            text: '用系统程序打开',
            onclick: function () { openExternal(entry.path); }
        }));

        host.appendChild(el('div', { class: 'preview-unsupported' }, [
            el('div', { class: 'empty-icon', text: '01' }),
            el('h2', { text: '无法在页面内预览' }),
            el('p', { class: 'muted', text: reason }),
            el('p', {
                class: 'muted',
                text: available
                    ? '可以切换到十六进制视图，按 16 字节一组查看文件内容。'
                    : '文件超过 32 MB，页面内不再读取。'
            }),
            el('p', { class: 'muted mono wrap', text: entry.path + ' · ' + D.fmtBytes(size) }),
            el('div', { class: 'unsupported-actions' }, actions)
        ]));
    }

    function renderBinaryView(host, entry) {
        note(host, '正在读取二进制内容…');

        fetchBuffer(entry.path).then(function (buffer) {
            D.clear(host);
            showBinary(host, entry, buffer);
        }).catch(function (error) {
            fail(host, entry, error);
        });
    }

    /** 十六进制查看器：分页 + 偏移跳转，行格式与 hexdump -C 一致。 */
    function showBinary(host, entry, buffer) {
        const bytes = new Uint8Array(buffer);
        const total = bytes.length;
        const pageBytes = window.HarnessBinary ? window.HarnessBinary.pageBytes : 4096;
        const pageCount = Math.max(1, Math.ceil(total / pageBytes));
        const kind = window.HarnessBinary ? window.HarnessBinary.signature(bytes) : null;

        let page = 0;

        const summary = el('span', {
            class: 'binary-summary',
            text: (kind || '未识别的二进制内容') + ' · ' + D.fmtBytes(total)
        });
        const range = el('span', { class: 'binary-range mono', text: '' });
        const prev = el('button', { class: 'btn btn-sm', text: '上一页' });
        const next = el('button', { class: 'btn btn-sm', text: '下一页' });
        const jump = el('input', {
            type: 'text', class: 'binary-jump', placeholder: '偏移 0x…',
            title: '输入十六进制（0x 前缀可省略）或十进制偏移，回车跳转'
        });
        const dump = el('pre', { class: 'binary-dump' });

        function renderPage() {
            if (total === 0) {
                dump.textContent = '（空文件）';
                range.textContent = '0 字节';
            } else {
                const offset = page * pageBytes;
                const end = Math.min(offset + pageBytes, total);

                dump.textContent = window.HarnessBinary ? window.HarnessBinary.dump(bytes, offset, end) : '';
                range.textContent = '0x' + padHex(offset) + ' – 0x' + padHex(end - 1) +
                    ' · 第 ' + (page + 1) + ' / ' + pageCount + ' 页';
            }

            prev.disabled = page <= 0;
            next.disabled = page >= pageCount - 1;
        }

        prev.addEventListener('click', function () {
            if (page > 0) {
                page -= 1;
                renderPage();
            }
        });

        next.addEventListener('click', function () {
            if (page < pageCount - 1) {
                page += 1;
                renderPage();
            }
        });

        jump.addEventListener('keydown', function (event) {
            if (event.key !== 'Enter') {
                return;
            }

            const parsed = window.HarnessBinary ? window.HarnessBinary.parseOffset(jump.value) : null;

            if (parsed === null) {
                jump.classList.add('invalid');
                jump.select();
                return;
            }

            jump.classList.remove('invalid');
            page = Math.min(pageCount - 1, Math.floor(parsed / pageBytes));
            renderPage();
            jump.blur();
        });

        host.appendChild(el('div', { class: 'binary-view' }, [
            el('div', { class: 'binary-toolbar' }, [
                summary,
                el('span', { class: 'grow' }),
                range,
                prev,
                next,
                jump
            ]),
            dump
        ]));

        renderPage();
    }

    function padHex(value) {
        let text = Math.max(0, value).toString(16);

        while (text.length < 8) {
            text = '0' + text;
        }

        return text;
    }

    function renderMarkdown(host, entry) {
        note(host, '正在读取…');

        if ((entry.size || 0) > 4 * 1024 * 1024) {
            return renderUnsupported(host, entry, 'markdown 文件超过 4 MB，不在页面内渲染');
        }

        fetchText(entry.path).then(function (text) {
            D.clear(host);

            const article = el('div', {
                class: 'markdown preview-markdown',
                html: MD.render(text, {
                    images: function (src) { return resolveImage(entry.path, src); }
                })
            });

            host.appendChild(article);
            loadInlineSvg(article);
        }).catch(function (error) {
            fail(host, entry, error);
        });
    }

    function renderDelimited(host, entry, ext) {
        note(host, '正在读取…');

        if ((entry.size || 0) > MAX_TEXT_BYTES) {
            return renderUnsupported(host, entry, '文件超过 2 MB，不在页面内展开');
        }

        fetchText(entry.path).then(function (text) {
            D.clear(host);

            const delimiter = ext === '.tsv' ? '\t' : sniffDelimiter(text);
            const rows = parseDelimited(text, delimiter);

            appendGrid(host, rows, rows.length + ' 行');
        }).catch(function (error) {
            fail(host, entry, error);
        });
    }

    function appendGrid(host, rows, label) {
        if (!rows || rows.length === 0) {
            host.appendChild(el('p', { class: 'preview-note', text: '（没有数据行）' }));
            return;
        }

        const table = el('table', { class: 'grid' });
        const thead = el('thead');
        const tbody = el('tbody');
        let width = 0;

        rows.slice(0, MAX_TABLE_ROWS).forEach(function (row, index) {
            const cells = (row || []).slice(0, MAX_TABLE_COLS);

            width = Math.max(width, cells.length);

            const tr = el('tr');

            cells.forEach(function (cell) {
                tr.appendChild(el(index === 0 ? 'th' : 'td', { text: cell == null ? '' : String(cell) }));
            });

            (index === 0 ? thead : tbody).appendChild(tr);
        });

        table.appendChild(thead);
        table.appendChild(tbody);
        host.appendChild(el('div', { class: 'table-wrap' }, [table]));

        const notes = [];

        if (label) {
            notes.push(label);
        }

        if (rows.length > MAX_TABLE_ROWS) {
            notes.push('只显示前 ' + MAX_TABLE_ROWS + ' 行');
        }

        if (width > MAX_TABLE_COLS) {
            notes.push('只显示前 ' + MAX_TABLE_COLS + ' 列');
        }

        if (notes.length > 0) {
            host.appendChild(el('p', { class: 'preview-note', text: notes.join(' · ') }));
        }
    }

    // ==================================================================
    // 图片 / HTML / PDF
    // ==================================================================

    function renderImage(host, entry) {
        const image = el('img', { class: 'preview-image', alt: entry.name, src: fileUrl(entry.path) });

        image.addEventListener('error', function () {
            fail(host, entry, new Error('图片无法解码或格式不受支持'));
        });

        host.appendChild(el('div', { class: 'preview-center' }, [image]));
    }

    function renderHtml(host, entry) {
        note(host, '正在读取…');

        if ((entry.size || 0) > MAX_TEXT_BYTES) {
            return renderUnsupported(host, entry, '文件超过 2 MB，不在页面内展开');
        }

        fetchText(entry.path).then(function (text) {
            D.clear(host);
            host.appendChild(el('p', {
                class: 'preview-note',
                text: 'HTML 在隔离沙箱里渲染：脚本、表单与同源访问都被禁用。'
            }));

            const frame = el('iframe', { class: 'preview-frame' });
            frame.setAttribute('sandbox', '');
            frame.setAttribute('srcdoc', text);
            host.appendChild(frame);
        }).catch(function (error) {
            fail(host, entry, error);
        });
    }

    function renderPdf(host, entry) {
        host.appendChild(el('p', {
            class: 'preview-note',
            text: '使用浏览器内置 PDF 查看器（可翻页、复制文字）。若下方空白，请用系统程序打开。'
        }));

        host.appendChild(el('iframe', { class: 'preview-frame', src: fileUrl(entry.path) }));
        host.appendChild(el('div', { class: 'preview-actions' }, [
            el('button', {
                class: 'btn btn-sm', text: '用系统程序打开',
                onclick: function () { openExternal(entry.path); }
            })
        ]));
    }

    // ==================================================================
    // Excel / Word / PowerPoint：交给各自的渲染库画出真实版面
    // ==================================================================

    let excelPreviewer = null;

    /** 切换文件时释放上一个表格预览器（x-spreadsheet 会挂全局监听）。 */
    function releasePreviewers() {
        if (excelPreviewer) {
            try {
                excelPreviewer.destroy();
            } catch (error) {
            }

            excelPreviewer = null;
        }
    }

    function renderSheet(host, entry) {
        note(host, '正在生成表格预览…');

        Vendor.loadStyle(Vendor.excelStyle)
            .then(function () { return Vendor.loadScript(Vendor.excelPreview); })
            .then(function () { return fetchBuffer(entry.path); })
            .then(function (buffer) {
                D.clear(host);

                const box = el('div', { class: 'excel-preview' });
                host.appendChild(box);

                excelPreviewer = window.jsPreviewExcel.init(box, {
                    minColLength: 24,
                    minRowLength: 20,
                    showContextmenu: false
                });

                return excelPreviewer.preview(buffer);
            }).catch(function (error) {
                fail(host, entry, error);
            });
    }

    /** 旧版 BIFF（.xls）与 ODS 不在 exceljs 的能力范围内，退回 SheetJS 表格。 */
    function renderSheetLegacy(host, entry) {
        note(host, '正在读取表格…');

        Vendor.loadScript(Vendor.xlsx).then(function () {
            return fetchBuffer(entry.path);
        }).then(function (buffer) {
            const book = window.XLSX.read(new Uint8Array(buffer), { type: 'array' });
            const names = book.SheetNames || [];

            D.clear(host);

            if (names.length === 0) {
                return renderUnsupported(host, entry, '工作簿里没有工作表');
            }

            const tabs = el('div', { class: 'sheet-tabs' });
            const body = el('div', { class: 'sheet-view' });

            const select = function (name) {
                Array.prototype.forEach.call(tabs.children, function (button) {
                    button.classList.toggle('active', button.getAttribute('data-name') === name);
                });

                D.clear(body);

                const rows = window.XLSX.utils.sheet_to_json(book.Sheets[name], {
                    header: 1, raw: false, defval: '', blankrows: false
                });

                appendGrid(body, rows, name);
            };

            names.forEach(function (name, index) {
                tabs.appendChild(el('button', {
                    class: 'tab' + (index === 0 ? ' active' : ''),
                    'data-name': name,
                    text: name,
                    onclick: function () { select(name); }
                }));
            });

            host.appendChild(tabs);
            host.appendChild(body);
            select(names[0]);
        }).catch(function (error) {
            fail(host, entry, error);
        });
    }

    function renderDocx(host, entry) {
        note(host, '正在生成文档预览…');

        Vendor.loadScript(Vendor.jszip)
            .then(function () { return Vendor.loadScript(Vendor.docx); })
            .then(function () { return fetchBuffer(entry.path); })
            .then(function (buffer) {
                D.clear(host);

                return window.docx.renderAsync(buffer, host, host, {
                    inWrapper: true,
                    breakPages: true,
                    ignoreLastRenderedPageBreak: true,
                    experimental: true,
                    useBase64URL: true,
                    renderHeaders: true,
                    renderFooters: true
                });
            }).catch(function (error) {
                fail(host, entry, error);
            });
    }

    function renderPptx(host, entry) {
        note(host, '正在生成幻灯片预览…');

        Vendor.loadScript(Vendor.pptx)
            .then(function () { return fetchBuffer(entry.path); })
            .then(function (buffer) {
                D.clear(host);

                const width = Math.max(480, Math.min(1120, host.clientWidth || 900));

                const previewer = window.pptxPreview.init(host, {
                    width: width,
                    height: Math.round(width * 9 / 16)
                });

                return previewer.preview(buffer).then(function () {
                    const rendered = host.querySelectorAll('[class*="pptx-preview-slide-wrapper"]').length;

                    if (rendered > 0) {
                        return;
                    }

                    // 某些导出工具生成的包结构不被渲染库支持：退回文字版，避免空白黑画布
                    return renderPptxFallback(host, entry, buffer, '渲染库无法解析这份演示文稿的结构');
                });
            }).catch(function (error) {
                fail(host, entry, error);
            });
    }

    function renderPptxFallback(host, entry, buffer, reason) {
        D.clear(host);

        host.appendChild(el('p', { class: 'preview-note', text: reason + '，已改用文字版预览。' }));

        return Vendor.loadScript(Vendor.jszip)
            .then(function () { return window.JSZip.loadAsync(buffer); })
            .then(function (zip) {
                const slides = [];

                zip.forEach(function (relative) {
                    const match = /^ppt\/slides\/slide(\d+)\.xml$/.exec(relative);

                    if (match) {
                        slides.push({ index: parseInt(match[1], 10), path: relative });
                    }
                });

                slides.sort(function (a, b) { return a.index - b.index; });

                return Promise.all(slides.map(function (slide) {
                    return zip.file(slide.path).async('string').then(function (xml) {
                        return { index: slide.index, paragraphs: slideParagraphs(xml) };
                    });
                }));
            }).then(function (slides) {
                if (!slides || slides.length === 0) {
                    return renderUnsupported(host, entry, '没有从演示文稿里读到幻灯片');
                }

                slides.forEach(function (slide) {
                    const body = slide.paragraphs.length === 0
                        ? [el('p', { class: 'muted', text: '（这一页没有文字）' })]
                        : slide.paragraphs.map(function (line, index) {
                            return el('p', { class: index === 0 ? 'ppt-title' : '', text: line });
                        });

                    host.appendChild(el('div', { class: 'ppt-text-card' }, [
                        el('div', { class: 'ppt-text-index', text: '第 ' + slide.index + ' 页' }),
                        el('div', { class: 'ppt-text-body' }, body)
                    ]));
                });
            });
    }

    // ==================================================================
    // 兜底状态
    // ==================================================================

    function renderUnsupported(host, entry, reason) {
        D.clear(host);
        host.appendChild(el('div', { class: 'preview-unsupported' }, [
            el('div', { class: 'empty-icon' }, ['?']),
            el('h2', { text: '无法在页面内预览' }),
            el('p', { class: 'muted', text: reason }),
            el('p', { class: 'muted mono wrap', text: entry.path + ' · ' + D.fmtBytes(entry.size || 0) }),
            el('button', {
                class: 'btn btn-primary', text: '用系统程序打开',
                onclick: function () { openExternal(entry.path); }
            })
        ]));
    }

    function fail(host, entry, error) {
        D.clear(host);
        host.appendChild(el('div', { class: 'preview-unsupported' }, [
            el('h2', { text: '预览失败' }),
            el('p', { class: 'muted', text: (error && error.message) || String(error) }),
            el('button', {
                class: 'btn btn-sm', text: '用系统程序打开',
                onclick: function () { openExternal(entry.path); }
            })
        ]));
    }

    function note(host, text) {
        host.appendChild(el('p', { class: 'preview-note', text: text }));
    }

    // ==================================================================
    // 宿主通信与小工具
    // ==================================================================

    function fileUrl(relative) {
        const parts = String(relative).split(/[\\/]/).filter(Boolean).map(function (part) {
            return encodeURIComponent(part);
        });

        return '/__file/' + parts.join('/');
    }

    /** 还原 markdown 渲染前做过的 HTML 转义（只处理本工程用到的实体）。 */
    function unescapeHtml(value) {
        return String(value)
            .replace(/&quot;/g, '"')
            .replace(/&#39;/g, "'")
            .replace(/&lt;/g, '<')
            .replace(/&gt;/g, '>')
            .replace(/&amp;/g, '&');
    }

    function decodePart(value) {
        try {
            return decodeURIComponent(value);
        } catch (error) {
            return value;
        }
    }

    /**
     * 把 markdown 里的图片地址解析成页面可访问的 URL。
     *
     * - 相对地址按 markdown 文件所在目录解析，最终走 `/__file/` 路由；
     * - 以 `/` 开头按工作区根目录解析（README 里常见的 `/docs/a.png`）；
     * - 远程图片与 `data:image/` 原样返回（入参已转义，可直接放进属性）；
     * - `file:` 等其它协议、锚点、越出工作区的 `../` 返回 null（保留原文，不发起请求）。
     *
     * @param {string} documentPath markdown 在工作区里的相对路径。
     * @param {string} escapedSrc   渲染器传入的 src，此时已经过 HTML 转义。
     */
    function resolveImage(documentPath, escapedSrc) {
        const src = String(escapedSrc || '').trim();

        if (!src) {
            return null;
        }

        if (/^(?:https?:)?\/\//i.test(src) || /^data:image\//i.test(src)) {
            return src;
        }

        if (src.charAt(0) === '#' || /^[a-z][a-z0-9+.-]*:/i.test(src)) {
            return null;
        }

        const plain = unescapeHtml(src).split('#')[0].split('?')[0].replace(/\\/g, '/');
        const segments = [];

        if (plain.charAt(0) !== '/') {
            const base = String(documentPath || '').replace(/\\/g, '/').split('/');

            base.pop();

            base.forEach(function (part) {
                if (part) {
                    segments.push(part);
                }
            });
        }

        const parts = plain.split('/');

        for (let i = 0; i < parts.length; i++) {
            const part = decodePart(parts[i]);

            if (!part || part === '.') {
                continue;
            }

            if (part === '..') {
                if (segments.length === 0) {
                    return null;
                }

                segments.pop();
                continue;
            }

            segments.push(part);
        }

        return segments.length === 0 ? null : fileUrl(segments.join('/'));
    }

    /**
     * 工作区里的 .svg 由资源路由按 text/plain 下发（防止主动内容与页面同源），
     * <img> 因此加载失败；这里退一步取回文本，用 data: URL 交给浏览器渲染。
     */
    function loadInlineSvg(root) {
        const images = root.querySelectorAll('img');

        Array.prototype.forEach.call(images, function (image) {
            const src = image.getAttribute('src') || '';

            if (!/\.svg(?:[?#]|$)/i.test(src)) {
                return;
            }

            image.addEventListener('error', function handler() {
                image.removeEventListener('error', handler);

                fetch(src, { cache: 'no-store' }).then(function (response) {
                    return response.ok ? response.text() : '';
                }).then(function (svg) {
                    if (svg) {
                        image.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(svg);
                    }
                }).catch(function () {
                });
            });
        });
    }

    function fetchText(relative) {
        return fetch(fileUrl(relative), { cache: 'no-store' }).then(function (response) {
            if (!response.ok) {
                throw new Error('读取失败：HTTP ' + response.status);
            }

            return response.text();
        });
    }

    function fetchBuffer(relative) {
        return fetch(fileUrl(relative), { cache: 'no-store' }).then(function (response) {
            if (!response.ok) {
                throw new Error('读取失败：HTTP ' + response.status);
            }

            return response.arrayBuffer();
        });
    }

    function openExternal(relative) {
        window.Harness.call('workspace.open-external', { path: relative }).catch(window.Harness.fail);
    }

    function extOf(path) {
        const name = String(path || '').split(/[\\/]/).pop() || '';
        const index = name.lastIndexOf('.');

        return index > 0 ? name.substring(index).toLowerCase() : '';
    }

    function prettyJson(text) {
        try {
            return JSON.stringify(JSON.parse(text), null, 2);
        } catch (error) {
            return text;
        }
    }

    function sniffDelimiter(text) {
        const line = String(text).split(/\r\n|\r|\n/)[0] || '';
        const candidates = [',', '\t', ';'];
        let best = ',';
        let bestCount = -1;

        candidates.forEach(function (delimiter) {
            const count = line.split(delimiter).length - 1;

            if (count > bestCount) {
                bestCount = count;
                best = delimiter;
            }
        });

        return best;
    }

    function parseDelimited(text, delimiter) {
        const rows = [];
        let row = [];
        let field = '';
        let quoted = false;

        for (let i = 0; i < text.length; i++) {
            const ch = text[i];

            if (quoted) {
                if (ch === '"') {
                    if (text[i + 1] === '"') {
                        field += '"';
                        i++;
                    } else {
                        quoted = false;
                    }
                } else {
                    field += ch;
                }
            } else if (ch === '"') {
                quoted = true;
            } else if (ch === delimiter) {
                row.push(field);
                field = '';
            } else if (ch === '\n') {
                row.push(field);
                rows.push(row);
                row = [];
                field = '';

                if (rows.length > 20000) {
                    break;
                }
            } else if (ch === '\r') {
                continue;
            } else {
                field += ch;
            }
        }

        if (field.length > 0 || row.length > 0) {
            row.push(field);
            rows.push(row);
        }

        return rows;
    }

    function slideParagraphs(xml) {
        const paragraphs = [];

        String(xml).split(/<\/a:p>/).forEach(function (block) {
            const texts = [];

            block.replace(/<a:t>([\s\S]*?)<\/a:t>/g, function (match, text) {
                texts.push(decodeXml(text));
                return match;
            });

            const line = texts.join('').trim();

            if (line.length > 0) {
                paragraphs.push(line);
            }
        });

        return paragraphs;
    }

    function decodeXml(text) {
        return String(text)
            .replace(/&lt;/g, '<')
            .replace(/&gt;/g, '>')
            .replace(/&quot;/g, '"')
            .replace(/&apos;/g, "'")
            .replace(/&#x([0-9a-fA-F]+);/g, function (m, hex) { return String.fromCharCode(parseInt(hex, 16)); })
            .replace(/&#(\d+);/g, function (m, num) { return String.fromCharCode(parseInt(num, 10)); })
            .replace(/&amp;/g, '&');
    }

    window.HarnessPreview = {
        open: open,
        fileUrl: fileUrl,
        resolveImage: resolveImage
    };
})();
