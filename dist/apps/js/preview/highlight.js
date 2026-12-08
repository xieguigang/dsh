/* ==========================================================================
   highlight.js —— 代码预览用的轻量语法高亮
   --------------------------------------------------------------------------
   不引入第三方库：按扩展名挑一组词法规则（注释 / 字符串 / 数字 / 关键字 / 类型），
   逐段扫描后输出「已转义」的 HTML 片段，因此可以安全地交给 innerHTML。

   只服务于文本预览（preview.js 的 renderText）：markdown 走富文本渲染、
   HTML 走沙箱 iframe，都不需要源码高亮。

   输出约定：换行与空白原样保留在片段里，行数不变，行号槽因此可以直接对齐。
   ========================================================================== */

(function () {
    'use strict';

    const ESCAPE = { '&': '&amp;', '<': '&lt;', '>': '&gt;' };

    const EMPTY = Object.create(null);

    const WORD = /[A-Za-z_$][A-Za-z0-9_$]*/y;
    const NUMBER = /(?:0[xX][0-9a-fA-F]+|0[bB][01]+|0[oO][0-7]+|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)/y;
    const VARIABLE = /\$[\w:{}$]+/y;
    const AT_RULE = /@[\w-]+/y;
    const HEX_COLOR = /#[0-9a-fA-F]{3,8}\b/y;
    const TAG_NAME = /[A-Za-z_:][\w:.-]*/y;

    /** 把空格分隔的关键字表转成大小写敏感的查找表。 */
    function words(text) {
        const table = Object.create(null);

        String(text).split(/\s+/).forEach(function (word) {
            if (word) {
                table[word] = true;
            }
        });

        return table;
    }

    /** 同一张表的小写版本，供大小写不敏感的语言（VB / SQL / PowerShell…）使用。 */
    function lowerWords(text) {
        const table = Object.create(null);

        String(text).split(/\s+/).forEach(function (word) {
            if (word) {
                table[word.toLowerCase()] = true;
            }
        });

        return table;
    }

    const KEYWORDS = {
        js: words('async await break case catch class const continue debugger default delete do else export extends finally for from function get if import in instanceof let new of return set static super switch this throw try typeof var void while with yield'),
        jsConstants: words('true false null undefined NaN Infinity'),
        jsTypes: words('Array ArrayBuffer BigInt Boolean Date Error JSON Map Math Number Object Promise Proxy Reflect RegExp Set String Symbol WeakMap WeakSet console document module process window require globalThis'),

        c: words('abstract as async await auto base bool break byte case catch char checked class const continue data decimal default defer delegate delete do double dyn else enum event explicit export extends extern fallthrough false final finally fixed float fn for foreach friend func function get global goto if impl implements implicit import in init inline instanceof int interface internal is lambda let lock long loop match mod module mut namespace native new nil noexcept not null object operator out override package params private protected pub public readonly record ref register return sealed self short signed sizeof stackalloc static struct super switch synchronized this throw throws trait transient true try type typedef typename typeof uint ulong unchecked union unsafe unsigned use using var virtual void volatile when where while yield'),
        cTypes: words('bool boolean byte char decimal double dynamic float int integer long object sbyte short string uint ulong ushort var void String Object Integer Long Boolean List Dictionary Array Task DateTime Guid'),

        vb: lowerWords('AddHandler AddressOf Alias And AndAlso As ByRef ByVal Call Case Catch Class Const Continue Declare Default Delegate Dim DirectCast Do Each Else ElseIf End Enum Erase Error Event Exit Finally For Friend Function Get GetType Global GoSub GoTo Handles If Implements Imports In Inherits Interface Is IsNot Let Lib Like Loop Me Mod Module MustInherit MustOverride MyBase MyClass Namespace New Next Not Of On Operator Option Optional Or OrElse Out Overloads Overridable Overrides ParamArray Partial Private Property Protected Public RaiseEvent ReDim RemoveHandler Resume Return Select Set Shadows Shared Static Step Stop Structure Sub SyncLock Throw To Try TryCast TypeOf Using Variant Wend When While Widening With WithEvents WriteOnly Xor'),
        vbConstants: lowerWords('True False Nothing'),
        vbTypes: lowerWords('Boolean Byte Char Date Decimal Double Integer Long Object SByte Short Single String UInteger ULong UShort'),

        py: words('and as assert async await break class continue def del elif else except finally for from global if import in is lambda nonlocal not or pass raise return try while with yield match case self cls'),
        pyConstants: words('True False None NotImplemented Ellipsis'),
        pyTypes: words('int float complex str bool list dict tuple set frozenset bytes bytearray object type range print len open super'),

        sh: words('if then else elif fi for while until do done case esac function return exit export local readonly declare unset shift source alias select in time coproc'),
        shBuiltins: words('echo printf read test cd pwd ls cp mv rm mkdir rmdir cat grep sed awk find chmod chown set trap eval exec sudo'),
        shConstants: words('true false'),

        ps: lowerWords('begin process end clean function filter param if elseif else switch foreach for while until do try catch finally throw trap return break continue exit in notin and or not like notlike match notmatch contains notcontains replace split join is isnot as'),

        sql: lowerWords('select from where insert into values update set delete create table alter drop index view join left right inner outer full cross on group by order having limit offset top distinct as and or not null is in like between exists case when then else end union all any some primary key foreign references default constraint unique check begin commit rollback transaction procedure trigger function returns declare cursor fetch while loop if'),
        sqlTypes: lowerWords('int integer bigint smallint tinyint decimal numeric float real double money char varchar nvarchar text ntext date datetime datetime2 smalldatetime time timestamp bit binary varbinary image uniqueidentifier'),

        json: words('true false null'),

        yaml: lowerWords('true false null yes no on off')
    };

    const SPECS = {
        js: {
            line: ['//'], block: ['/*', '*/'], quotes: ['"', "'", '`'],
            keywords: KEYWORDS.js, types: KEYWORDS.jsTypes, constants: KEYWORDS.jsConstants
        },
        c: {
            line: ['//'], block: ['/*', '*/'], quotes: ['"', "'"],
            keywords: KEYWORDS.c, types: KEYWORDS.cTypes
        },
        vb: {
            line: ["'"], block: null, quotes: ['"'], doubled: true, rem: true, ci: true,
            keywords: KEYWORDS.vb, types: KEYWORDS.vbTypes, constants: KEYWORDS.vbConstants
        },
        py: {
            line: ['#'], block: null, quotes: ['"', "'"], triple: ['"""', "'''"],
            keywords: KEYWORDS.py, types: KEYWORDS.pyTypes, constants: KEYWORDS.pyConstants
        },
        sh: {
            line: ['#'], block: null, quotes: ['"', "'"], variables: true,
            keywords: KEYWORDS.sh, types: KEYWORDS.shBuiltins, constants: KEYWORDS.shConstants
        },
        ps: {
            line: ['#'], block: ['<#', '#>'], quotes: ['"', "'"], variables: true, ci: true,
            keywords: KEYWORDS.ps
        },
        sql: {
            line: ['--'], block: ['/*', '*/'], quotes: ["'", '"'], ci: true,
            keywords: KEYWORDS.sql, types: KEYWORDS.sqlTypes
        },
        json: {
            line: [], block: null, quotes: ['"'],
            constants: KEYWORDS.json
        },
        css: {
            line: [], block: ['/*', '*/'], quotes: ['"', "'"], atRules: true, hex: true
        },
        yaml: {
            line: ['#'], block: null, quotes: ['"', "'"], ci: true,
            constants: KEYWORDS.yaml
        },
        ini: {
            line: ['#', ';'], block: null, quotes: ['"', "'"], ci: true,
            constants: KEYWORDS.yaml
        },
        xml: { markup: true }
    };

    const LANG_BY_EXT = {
        '.js': 'js', '.mjs': 'js', '.cjs': 'js', '.jsx': 'js', '.ts': 'js', '.tsx': 'js',
        '.cs': 'c', '.java': 'c', '.go': 'c', '.rs': 'c', '.c': 'c', '.h': 'c', '.cc': 'c',
        '.cpp': 'c', '.cxx': 'c', '.hpp': 'c', '.kt': 'c', '.kts': 'c', '.swift': 'c',
        '.scala': 'c', '.dart': 'c',
        '.vb': 'vb', '.vbs': 'vb',
        '.py': 'py', '.rb': 'py', '.r': 'py',
        '.sh': 'sh', '.bash': 'sh', '.zsh': 'sh', '.bat': 'sh', '.cmd': 'sh',
        '.ps1': 'ps', '.psm1': 'ps', '.psd1': 'ps',
        '.sql': 'sql',
        '.json': 'json',
        '.css': 'css', '.scss': 'css', '.less': 'css',
        '.yaml': 'yaml', '.yml': 'yaml', '.toml': 'yaml', '.env': 'yaml', '.gitignore': 'yaml',
        '.ini': 'ini', '.cfg': 'ini', '.conf': 'ini', '.properties': 'ini',
        '.xml': 'xml', '.xaml': 'xml', '.xsd': 'xml', '.xsl': 'xml', '.xslt': 'xml', '.svg': 'xml',
        '.slnx': 'xml', '.vbproj': 'xml', '.csproj': 'xml', '.fsproj': 'xml', '.vcxproj': 'xml',
        '.vcproj': 'xml', '.props': 'xml', '.targets': 'xml', '.nuspec': 'xml', '.config': 'xml',
        '.resx': 'xml', '.user': 'xml', '.filters': 'xml', '.ruleset': 'xml'
    };

    function escapeHtml(text) {
        return String(text).replace(/[&<>]/g, function (ch) { return ESCAPE[ch]; });
    }

    /** 超过这个长度的文件不再着色：避免压缩后的单行大文件把界面卡住。 */
    const MAX_HIGHLIGHT_CHARS = 512 * 1024;

    function matchAny(text, index, prefixes) {
        for (let i = 0; i < prefixes.length; i++) {
            if (text.startsWith(prefixes[i], index)) {
                return prefixes[i];
            }
        }

        return null;
    }

    function isDigit(ch) {
        return ch >= '0' && ch <= '9';
    }

    /** 从引号处扫到闭引号；未闭合时停在行尾，避免一个引号吞掉整个文件。 */
    function scanString(text, start, quote, doubled) {
        let i = start + 1;

        while (i < text.length) {
            const ch = text[i];

            if (ch === '\\') {
                i += 2;
                continue;
            }

            if (ch === quote) {
                if (doubled && text[i + 1] === quote) {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            if (ch === '\n' && quote !== '`') {
                return i;
            }

            i++;
        }

        return text.length;
    }

    // ==================================================================
    // 词法扫描
    // ==================================================================

    function tokenize(text, spec) {
        const tokens = [];
        const keywords = spec.keywords || EMPTY;
        const types = spec.types || EMPTY;
        const constants = spec.constants || EMPTY;
        let plain = '';
        let i = 0;

        function push(kind, value) {
            if (plain) {
                tokens.push({ kind: null, text: plain });
                plain = '';
            }

            tokens.push({ kind: kind, text: value });
        }

        while (i < text.length) {
            const ch = text[i];

            if (spec.block && text.startsWith(spec.block[0], i)) {
                const end = text.indexOf(spec.block[1], i + spec.block[0].length);
                const stop = end < 0 ? text.length : end + spec.block[1].length;

                push('comment', text.slice(i, stop));
                i = stop;
                continue;
            }

            if (spec.triple) {
                const triple = matchAny(text, i, spec.triple);

                if (triple) {
                    const end = text.indexOf(triple, i + triple.length);
                    const stop = end < 0 ? text.length : end + triple.length;

                    push('string', text.slice(i, stop));
                    i = stop;
                    continue;
                }
            }

            if (spec.line && spec.line.length > 0 && matchAny(text, i, spec.line)) {
                const end = text.indexOf('\n', i);
                const stop = end < 0 ? text.length : end;

                push('comment', text.slice(i, stop));
                i = stop;
                continue;
            }

            if (spec.quotes && spec.quotes.indexOf(ch) >= 0) {
                const stop = scanString(text, i, ch, spec.doubled);

                push('string', text.slice(i, stop));
                i = stop;
                continue;
            }

            if (spec.hex && ch === '#') {
                HEX_COLOR.lastIndex = i;

                const hex = HEX_COLOR.exec(text);

                if (hex) {
                    push('number', hex[0]);
                    i += hex[0].length;
                    continue;
                }
            }

            if (spec.variables && ch === '$') {
                VARIABLE.lastIndex = i;

                const variable = VARIABLE.exec(text);

                if (variable) {
                    push('variable', variable[0]);
                    i += variable[0].length;
                    continue;
                }
            }

            if (spec.atRules && ch === '@') {
                AT_RULE.lastIndex = i;

                const rule = AT_RULE.exec(text);

                if (rule) {
                    push('keyword', rule[0]);
                    i += rule[0].length;
                    continue;
                }
            }

            if (isDigit(ch)) {
                NUMBER.lastIndex = i;

                const number = NUMBER.exec(text);

                if (number) {
                    push('number', number[0]);
                    i += number[0].length;
                    continue;
                }
            }

            WORD.lastIndex = i;

            const word = WORD.exec(text);

            if (word) {
                const matched = word[0];
                const key = spec.ci ? matched.toLowerCase() : matched;

                if (spec.rem && key === 'rem') {
                    const end = text.indexOf('\n', i);
                    const stop = end < 0 ? text.length : end;

                    push('comment', text.slice(i, stop));
                    i = stop;
                    continue;
                }

                let kind = null;

                if (keywords[key]) {
                    kind = 'keyword';
                } else if (types[key]) {
                    kind = 'type';
                } else if (constants[key]) {
                    kind = 'constant';
                }

                if (kind) {
                    push(kind, matched);
                } else {
                    plain += matched;
                }

                i += matched.length;
                continue;
            }

            plain += ch;
            i++;
        }

        if (plain) {
            tokens.push({ kind: null, text: plain });
        }

        return tokens;
    }

    // ==================================================================
    // XML / XAML：标签名与属性名分色，其余按纯文本
    // ==================================================================

    function scanTagEnd(text, start) {
        let i = start + 1;
        let quote = null;

        while (i < text.length) {
            const ch = text[i];

            if (quote) {
                if (ch === quote) {
                    quote = null;
                }
            } else if (ch === '"' || ch === "'") {
                quote = ch;
            } else if (ch === '>') {
                return i + 1;
            }

            i++;
        }

        return text.length;
    }

    function tokenizeTag(tag) {
        const tokens = [];
        let plain = '';
        let i = 0;
        let first = true;

        function push(kind, value) {
            if (plain) {
                tokens.push({ kind: null, text: plain });
                plain = '';
            }

            tokens.push({ kind: kind, text: value });
        }

        while (i < tag.length) {
            const ch = tag[i];

            if (ch === '"' || ch === "'") {
                const stop = scanString(tag, i, ch, false);

                push('string', tag.slice(i, stop));
                i = stop;
                continue;
            }

            TAG_NAME.lastIndex = i;

            const name = TAG_NAME.exec(tag);

            if (name) {
                push(first ? 'tag' : 'attr', name[0]);
                first = false;
                i += name[0].length;
                continue;
            }

            plain += ch;
            i++;
        }

        if (plain) {
            tokens.push({ kind: null, text: plain });
        }

        return tokens;
    }

    function tokenizeMarkup(text) {
        const tokens = [];
        let plain = '';
        let i = 0;

        function push(kind, value) {
            if (plain) {
                tokens.push({ kind: null, text: plain });
                plain = '';
            }

            tokens.push({ kind: kind, text: value });
        }

        while (i < text.length) {
            if (text.startsWith('<!--', i)) {
                const end = text.indexOf('-->', i + 4);
                const stop = end < 0 ? text.length : end + 3;

                push('comment', text.slice(i, stop));
                i = stop;
                continue;
            }

            if (text.startsWith('<![CDATA[', i)) {
                const end = text.indexOf(']]>', i + 9);
                const stop = end < 0 ? text.length : end + 3;

                push('string', text.slice(i, stop));
                i = stop;
                continue;
            }

            if (text[i] === '<') {
                const stop = scanTagEnd(text, i);

                if (plain) {
                    tokens.push({ kind: null, text: plain });
                    plain = '';
                }

                const inner = tokenizeTag(text.slice(i, stop));

                inner.forEach(function (token) {
                    tokens.push(token);
                });

                i = stop;
                continue;
            }

            plain += text[i];
            i++;
        }

        if (plain) {
            tokens.push({ kind: null, text: plain });
        }

        return tokens;
    }

    // ==================================================================
    // 对外接口
    // ==================================================================

    /**
     * 高亮一段代码。
     * @param {string} text 原始代码（可含换行）。
     * @param {string} ext  扩展名，形如 `.js`；未知扩展名按纯文本处理。
     * @returns {string} 已转义的 HTML 片段，可直接赋给 innerHTML。
     */
    function highlight(text, ext) {
        const source = String(text == null ? '' : text);

        if (source.length > MAX_HIGHLIGHT_CHARS) {
            return escapeHtml(source);
        }

        const spec = SPECS[LANG_BY_EXT[String(ext || '').toLowerCase()]];

        if (!spec) {
            return escapeHtml(source);
        }

        const tokens = spec.markup ? tokenizeMarkup(source) : tokenize(source, spec);

        return tokens.map(function (token) {
            const safe = escapeHtml(token.text);

            return token.kind ? '<span class="tok-' + token.kind + '">' + safe + '</span>' : safe;
        }).join('');
    }

    /** 扩展名是否支持高亮（供界面决定是否显示语言标签）。 */
    function supports(ext) {
        return !!SPECS[LANG_BY_EXT[String(ext || '').toLowerCase()]];
    }

    window.HarnessHighlight = {
        highlight: highlight,
        supports: supports,
        escapeHtml: escapeHtml
    };
})();
