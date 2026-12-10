/* ==========================================================================
   tools.js —— 工具浏览器：查看沙盒 function tool 的说明与参数，逐个启用 / 禁用
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;

    /** 视图本地状态：列表数据不放进 app 的持久状态，避免每次重绘都请求宿主。 */
    const local = {
        query: '',
        selected: null,
        data: null,
        loading: false,
        error: null,
        expanded: new Set(),   // 展开的树节点（"src:sandbox" / "src:sandbox|cat:文件"）
        expandedReady: false,
        workspace: null,
        editor: null,          // 正在编辑的脚本：{ file, source, error, saving, loading, isNew }
        confirmDelete: null    // 等待二次确认的脚本工具名
    };

    /** 树的第一层：工具来源。沙盒排在最前，符合「沙盒 function tool 浏览器」的定位。 */
    const SOURCES = [
        { key: 'sandbox', label: '沙盒工具' },
        { key: 'skill', label: '技能工具' },
        { key: 'workbench', label: '工作台工具' },
        { key: 'script', label: '脚本工具' }
    ];

    /** 新建脚本时的模板：分别演示 JSDoc 与 LuaDoc，以及可用的宿主对象。 */
    const SCRIPT_TEMPLATES = {
        javascript: [
            '/**',
            ' * 说明这个工具做什么、什么时候使用。',
            ' *',
            ' * @param {string} folder 相对工作区的目录，例如 "src"。',
            ' * @param {number} [limit=10] 最多返回多少项。',
            ' * @returns {string} 返回给模型的文本或 JSON。',
            ' */',
            'function new_tool(folder, limit) {',
            "    const target = path.join(harness.workspace, folder || '.');",
            '    const names = fs.readdirSync(target).slice(0, Number(limit) || 10);',
            '',
            "    return folder + ' 下前 ' + names.length + ' 项：' + names.join(', ');",
            '}',
            ''
        ].join('\n'),

        lua: [
            '--- 说明这个工具做什么、什么时候使用。',
            '---',
            '---@param folder string 相对工作区的目录，例如 "src"。',
            '---@param limit? number 最多返回多少项（可选）。',
            '---@return string 返回给模型的文本或 JSON。',
            'function new_tool(folder, limit)',
            '    local target = (harness.workspace or "") .. "\\\\" .. (folder or ".")',
            '    local count = limit or 10',
            '    return folder .. " 下最多 " .. tostring(count) .. " 项，工作区：" .. target',
            'end',
            ''
        ].join('\n')
    };

    // ==================================================================
    // 数据
    // ==================================================================

    function load(force) {
        if (local.loading) {
            return;
        }

        if (local.data && !force) {
            return;
        }

        const H = window.Harness;

        if (!H.state.workspace || !H.state.workspace.path) {
            local.data = null;
            local.error = null;
            return;
        }

        local.loading = true;
        local.error = null;

        H.call('tool.list')
            .then(function (data) {
                local.data = data;
                local.loading = false;

                if (!local.selected && data.tools && data.tools.length > 0) {
                    local.selected = data.tools[0].name;
                }

                H.render();
            })
            .catch(function (error) {
                local.loading = false;
                local.error = error.message;
                H.fail(error);
                H.render();
            });
    }

    function invalidate() {
        local.data = null;
        local.selected = null;
    }

    function tools() {
        return (local.data && local.data.tools) || [];
    }

    function filtered() {
        const query = local.query.trim().toLowerCase();

        if (!query) {
            return tools();
        }

        return tools().filter(function (tool) {
            return (tool.name || '').toLowerCase().indexOf(query) >= 0 ||
                (tool.summary || '').toLowerCase().indexOf(query) >= 0 ||
                (tool.category || '').toLowerCase().indexOf(query) >= 0;
        });
    }

    function find(name) {
        return tools().filter(function (tool) { return tool.name === name; })[0] || null;
    }

    function isAskMode() {
        return Boolean(local.data && local.data.mode === 'Ask') ||
            Boolean(window.Harness.state.session && window.Harness.state.session.mode === 'Ask');
    }

    function normalSource(source) {
        return source === 'skill' || source === 'workbench' || source === 'script' ? source : 'sandbox';
    }

    function sourceLabel(source) {
        const key = normalSource(source);
        const found = SOURCES.filter(function (item) { return item.key === key; })[0];

        return found ? found.label : (source || '工具');
    }

    function enabledCount(items) {
        return items.filter(function (tool) { return tool.enabled; }).length;
    }

    /** 首次拿到目录时默认展开所有来源与分类，之后尊重用户的折叠状态。 */
    function ensureExpanded() {
        if (local.expandedReady || !local.data) {
            return;
        }

        local.expandedReady = true;

        tools().forEach(function (tool) {
            const key = 'src:' + normalSource(tool.source);

            local.expanded.add(key);
            local.expanded.add(key + '|cat:' + (tool.category || ''));
        });
    }

    function toggleGroup(key) {
        if (local.expanded.has(key)) {
            local.expanded.delete(key);
        } else {
            local.expanded.add(key);
        }

        refreshSidebar();
    }

    /** 只重绘侧边栏，并保留搜索框的焦点与光标位置。 */
    function refreshSidebar() {
        if (window.Harness.state.view !== 'tools') {
            return;
        }

        const active = document.activeElement;
        const focused = !!active && active.id === 'toolsSearch';
        const caret = focused ? active.selectionStart : 0;

        window.Harness.renderSidebar();

        if (focused) {
            const input = document.getElementById('toolsSearch');

            if (input) {
                input.focus();

                try {
                    input.setSelectionRange(caret, caret);
                } catch (error) {
                }
            }
        }
    }

    // ==================================================================
    // 侧边栏
    // ==================================================================

    function renderSidebar(state, host) {
        D.clear(host);

        if (!state.workspace || !state.workspace.path) {
            host.appendChild(el('div', { class: 'sidebar-header' }, [el('span', { text: '工具 / Tools' })]));
            host.appendChild(el('p', { class: 'sidebar-note', text: '先选择一个工作区' }));

            return;
        }

        // 工作区换了：缓存目录立刻作废，树的折叠状态与正在编辑的脚本也回到默认
        if (local.workspace !== state.workspace.path) {
            local.workspace = state.workspace.path;
            local.editor = null;
            local.confirmDelete = null;
        }

        if (local.data && local.data.workspace !== state.workspace.path) {
            local.data = null;
            local.selected = null;
            local.expanded.clear();
            local.expandedReady = false;
        }

        load(false);

        host.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: '工具 / Tools' }),
            el('span', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button',
                    id: 'toolsNewScript',
                    title: '新建 JavaScript 工具函数',
                    onclick: function () { startCreate(); }
                }, [el('span', { text: '＋' })]),
                el('button', {
                    class: 'icon-button',
                    title: '重新读取工具目录',
                    onclick: function () { load(true); }
                }, [el('span', { text: '⟳' })])
            ])
        ]));

        const search = el('input', {
            type: 'search',
            id: 'toolsSearch',
            placeholder: '搜索工具名 / 说明…',
            value: local.query
        });

        search.addEventListener('input', function () {
            local.query = search.value;
            refreshSidebar();
        });

        host.appendChild(el('div', { class: 'search-box' }, [search]));

        const content = el('div', { class: 'sidebar-content' });

        if (local.loading && !local.data) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '正在读取工具目录…' }));
        } else if (local.error) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '读取失败：' + local.error }));
        } else if (!local.data) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '尚未加载工具目录' }));
        } else {
            const ask = isAskMode();

            if (local.query.trim()) {
                appendSearchResults(content, ask);
            } else {
                ensureExpanded();
                appendTree(content, ask);
            }
        }

        host.appendChild(content);

        const scriptErrors = (local.data && local.data.scriptErrors) || [];

        if (scriptErrors.length > 0) {
            host.appendChild(el('p', { class: 'sidebar-note warn', text: '脚本解析问题 ' + scriptErrors.length + ' 条' }));

            scriptErrors.slice(0, 3).forEach(function (message) {
                host.appendChild(el('p', { class: 'sidebar-note faint', text: message }));
            });
        }

        if (local.data) {
            host.appendChild(el('p', { class: 'sidebar-note' }, [
                el('span', { text: local.data.enabledCount + ' / ' + local.data.total + ' 已启用 · 当前模式生效 ' + local.data.effectiveCount + ' 个' }),
                el('br'),
                el('span', { text: '设置保存在 ' + (state.workspace.path || '') + '\\.harness\\tools.json' })
            ]));
        }
    }

    // ==================================================================
    // 工具树
    // ==================================================================

    function appendTree(host, ask) {
        const all = tools();
        let rendered = 0;

        SOURCES.forEach(function (source) {
            const items = all.filter(function (tool) { return normalSource(tool.source) === source.key; });

            if (items.length === 0) {
                return;
            }

            const key = 'src:' + source.key;
            const open = local.expanded.has(key);

            const skillOff = source.key === 'skill' && local.data.skillToolsEnabled === false;
            const meta = skillOff
                ? '工作区已关闭'
                : enabledCount(items) + ' / ' + items.length + ' 启用';

            host.appendChild(groupRow(0, key, open, source.label, meta));
            rendered += 1;

            if (!open) {
                return;
            }

            const categories = (local.data.groups || []).filter(function (name) {
                return items.some(function (tool) { return tool.category === name; });
            });

            categories.forEach(function (name) {
                const leaves = items.filter(function (tool) { return tool.category === name; });

                if (leaves.length === 0) {
                    return;
                }

                const childKey = key + '|cat:' + name;
                const childOpen = local.expanded.has(childKey);

                host.appendChild(groupRow(1, childKey, childOpen, name, leaves.length + ' 个函数'));

                if (!childOpen) {
                    return;
                }

                leaves.forEach(function (tool) {
                    host.appendChild(toolRow(tool, 2, ask));
                });
            });
        });

        if (rendered === 0) {
            host.appendChild(el('p', { class: 'sidebar-note', text: '工具目录为空' }));
        }
    }

    /** 分组一律用文件夹素材图标，工具函数用源码素材图标。 */
    const FOLDER_ICON_URL = '/assets/icons8-file-explorer-new-96.png';
    const FUNCTION_ICON_URL = '/assets/icons8-source-code-96.png';

    function treeIcon(url, dim) {
        return el('img', {
            class: 'tree-icon' + (dim ? ' dim' : ''),
            src: url,
            alt: '',
            draggable: 'false'
        });
    }

    function groupRow(depth, key, open, label, meta) {
        return el('div', {
            class: 'tree-row tree-group',
            title: label,
            style: { paddingLeft: (depth * 14 + 6) + 'px' },
            onclick: function () { toggleGroup(key); }
        }, [
            el('span', { class: 'tree-chevron', text: open ? '▾' : '▸' }),
            treeIcon(FOLDER_ICON_URL, false),
            el('span', { class: 'tree-name', text: label }),
            el('span', { class: 'tree-meta', text: meta })
        ]);
    }

    /** 工具在当前工作区 / 模式下不可用的原因（没有特殊原因时返回 null）。 */
    function toolState(tool, ask) {
        const data = local.data || {};

        if (tool.source === 'skill' && data.skillToolsEnabled === false) {
            return { cls: 'tree-meta warn', text: '工作区已关闭' };
        }

        if (!tool.enabled) {
            return { cls: 'tree-meta warn', text: '已禁用' };
        }

        if (ask && !tool.readonlySafe) {
            return { cls: 'tree-meta err', text: '问答不可用' };
        }

        if (data.mode === 'SkillAuthoring' && !tool.effective) {
            return { cls: 'tree-meta err', text: '当前模式不可用' };
        }

        return null;
    }

    function toolRow(tool, depth, ask) {
        const active = local.selected === tool.name;
        const disabled = !tool.enabled;
        const state = toolState(tool, ask);
        let metaClass = 'tree-meta';
        let metaText = (tool.parameters || []).length + ' 参数';

        if (state) {
            metaClass = state.cls;
            metaText = state.text;
        }

        return el('div', {
            class: 'tree-row' + (active ? ' active' : ''),
            title: tool.summary || tool.name,
            style: { paddingLeft: (depth * 14 + 6) + 'px' },
            onclick: function () {
                local.selected = tool.name;
                window.Harness.render();
            }
        }, [
            el('span', { class: 'tree-chevron' }),
            treeIcon(FUNCTION_ICON_URL, disabled),
            el('span', { class: 'tree-name', text: tool.name }),
            el('span', { class: metaClass, text: metaText })
        ]);
    }

    function appendSearchResults(host, ask) {
        const items = filtered();

        if (items.length === 0) {
            host.appendChild(el('p', { class: 'sidebar-note', text: '没有匹配的工具' }));
            return;
        }

        items.forEach(function (tool) {
            const active = local.selected === tool.name;
            const disabled = !tool.enabled;
            const state = toolState(tool, ask);
            let metaClass = 'tree-meta';
            let metaText = sourceLabel(tool.source) + ' / ' + (tool.category || '');

            if (state) {
                metaClass = state.cls;
                metaText = state.text;
            }

            host.appendChild(el('div', {
                class: 'tree-row' + (active ? ' active' : ''),
                title: tool.summary || tool.name,
                style: { paddingLeft: '6px' },
                onclick: function () {
                    local.selected = tool.name;
                    window.Harness.render();
                }
            }, [
                treeIcon(FUNCTION_ICON_URL, disabled),
                el('span', { class: 'tree-name', text: tool.name }),
                el('span', { class: metaClass, text: metaText })
            ]));
        });
    }

    // ==================================================================
    // 编辑器
    // ==================================================================

    function renderEditor(state, host) {
        D.clear(host);

        if (!state.workspace || !state.workspace.path) {
            host.appendChild(emptyState('先选择一个工作区', '工具目录属于某个工作区沙盒；打开工作区后就能看到可用的工具函数。'));

            return;
        }

        if (local.editor) {
            host.appendChild(renderScriptEditor());
            return;
        }

        const tool = find(local.selected);

        if (!tool) {
            host.appendChild(renderOverview());
            return;
        }

        host.appendChild(renderDetail(tool));
    }

    function renderOverview() {
        const data = local.data;

        if (!data) {
            return el('div', { class: 'view-pad' }, [
                el('h2', { class: 'section-title', text: '工具浏览器' }),
                el('p', { class: 'muted', text: local.loading ? '正在读取工具目录…' : '左侧选择一个工具查看参数，或点击刷新重新读取。' })
            ]);
        }

        const num = D.fmtNumber;

        return el('div', { class: 'view-pad' }, [
            el('h2', { class: 'section-title', text: '工具浏览器' }),
            el('p', { class: 'muted', text: '这里列出当前工作区注册的全部 function tool。关闭某个工具后，下一轮请求里模型就看不到它；也可以点左上角的「＋」用 JavaScript 新建自己的工具。' }),
            el('div', { class: 'stat-grid' }, [
                statCard('已启用', num(data.enabledCount), '工作区设置'),
                statCard('目录总数', num(data.total), '沙盒 + 技能 + 工作台 + 脚本'),
                statCard('当前模式生效', num(data.effectiveCount), data.modeLabel + '模式'),
                statCard('会话模式', data.modeLabel || '标准', data.modeDescription || '')
            ]),
            el('p', { class: 'inline-hint', text: '提示：写文件 / 执行命令 / 外网访问类工具默认关闭，需要在这里手动打开；打开后仍会经过沙盒权限弹窗。' }),
            el('p', { class: 'inline-hint', text: '脚本工具由工作区的 .harness\\tools\\*.js 提供，在宿主进程内运行（权限与工作台相同），请只保存可信代码。' }),
            local.data && local.data.skillToolsEnabled === false
                ? el('p', { class: 'inline-hint', text: '工作区已关闭技能工具：list / load / read / execute / create_skill 都不会注册给模型。可到「工作区」页重新启用。' })
                : null
        ]);
    }

    function statCard(label, value, hint) {
        return el('div', { class: 'stat-card' }, [
            el('div', { class: 'label', text: label }),
            el('div', { class: 'value', text: String(value) }),
            hint ? el('div', { class: 'hint', text: hint }) : null
        ]);
    }

    function renderDetail(tool) {
        const ask = isAskMode();
        const data = local.data || {};
        const skillBlocked = tool.source === 'skill' && data.skillToolsEnabled === false;
        const narrowed = (ask || data.mode === 'SkillAuthoring') && !tool.effective;
        const header = el('div', { class: 'detail-header' }, [
            el('div', {}, [
                el('h2', { class: 'section-title', text: tool.name }),
                el('div', { class: 'tag-row' }, [
                    el('span', { class: 'tag', text: tool.category }),
                    el('span', {
                        class: 'chip chip-outline',
                        text: tool.source === 'sandbox' ? '沙盒工具' :
                            tool.source === 'skill' ? '技能工具' :
                                tool.source === 'script' ? '脚本工具' : '工作台工具'
                    }),
                    tool.destructive ? el('span', { class: 'chip chip-warn', text: '会写文件 / 执行代码' }) : null,
                    tool.editable ? el('span', {
                        class: 'chip',
                        text: /\.lua$/i.test(tool.scriptPath || '') ? 'Lua' : 'JavaScript'
                    }) : null,
                    tool.readonlySafe ? el('span', { class: 'chip chip-ok', text: '问答模式可用' }) : el('span', { class: 'chip chip-err', text: '问答模式不可用' }),
                    skillBlocked ? el('span', { class: 'chip chip-warn', text: '工作区已关闭技能工具' }) : null,
                    narrowed && !skillBlocked ? el('span', { class: 'chip chip-err', text: '当前模式未注册' }) : null
                ])
            ]),
            tool.togglable
                ? renderSwitch(tool)
                : el('span', {
                    class: 'chip ' + (skillBlocked ? 'chip-warn' : 'chip-outline'),
                    text: skillBlocked ? '工作区已关闭技能工具' : '由所属插件控制'
                })
        ]);

        const body = [
            header,
            el('p', { class: 'tool-summary', text: tool.summary || '（没有说明）' }),
            scriptSection(tool),
            el('h3', { class: 'section-title', text: '参数' }),
            renderParameters(tool),
            el('p', {
                class: 'inline-hint',
                text: tool.editable
                    ? '这个工具由 JavaScript 函数实现：名称、说明与参数都解析自脚本里的 JSDoc；保存脚本后立即生效。'
                    : '工具名与参数说明直接来自工具方法上的注解脱，和真正发给模型的 schema 同源。'
            })
        ];

        return el('div', { class: 'view-pad tool-detail' }, body);
    }

    function renderSwitch(tool) {
        const input = el('input', { type: 'checkbox', checked: tool.enabled });
        const text = el('span', { text: tool.enabled ? '已启用' : '已禁用' });

        input.addEventListener('change', function () {
            toggle(tool.name, input.checked);
        });

        return el('label', { class: 'switch', title: '启用 / 禁用这个工具' }, [
            input,
            el('span', { class: 'track' }),
            text
        ]);
    }

    function renderParameters(tool) {
        const parameters = tool.parameters || [];

        if (parameters.length === 0) {
            return el('p', { class: 'muted', text: '这个工具没有参数。' });
        }

        const head = el('thead', {}, [
            el('tr', {}, [
                el('th', { text: '参数' }),
                el('th', { text: '类型' }),
                el('th', { text: '必填' }),
                el('th', { text: '说明' }),
                el('th', { text: '默认值' })
            ])
        ]);

        const body = el('tbody', {});

        parameters.forEach(function (parameter) {
            body.appendChild(el('tr', {}, [
                el('td', { class: 'mono', text: parameter.name || '' }),
                el('td', { class: 'mono', text: parameter.type || '' }),
                el('td', { text: parameter.required ? '是' : '否' }),
                el('td', { class: 'wrap', text: parameter.description || '' }),
                el('td', { class: 'mono', text: parameter.default === null || parameter.default === undefined ? '—' : String(parameter.default) })
            ]));
        });

        return el('div', { class: 'table-wrap' }, [el('table', { class: 'grid' }, [head, body])]);
    }

    function scriptSection(tool) {
        if (!tool.editable) {
            return null;
        }

        const path = tool.scriptPath || '';
        const file = path.split(/[\\/]/).pop() || '';

        return el('div', { class: 'script-panel' }, [
            el('div', { class: 'script-panel-head' }, [
                el('h3', { class: 'section-title', text: '脚本' }),
                el('span', { class: 'faint mono', text: file })
            ]),
            el('div', { class: 'script-actions' }, [
                el('button', {
                    class: 'btn btn-sm', text: '编辑脚本',
                    onclick: function () { startEdit(tool); }
                }),
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    text: local.confirmDelete === tool.name ? '确认删除' : '删除脚本',
                    onclick: function () { deleteScript(tool); }
                })
            ]),
            el('p', {
                class: 'inline-hint',
                text: '脚本位置：' + (path || '—') + '；保存后立即重载工具目录。'
            })
        ]);
    }

    function startCreate(language) {
        const target = language === 'lua' ? 'lua' : 'javascript';

        local.editor = {
            file: '', source: SCRIPT_TEMPLATES[target], language: target,
            error: null, saving: false, loading: false, isNew: true
        };
        local.selected = null;
        local.confirmDelete = null;
        window.Harness.render();
    }

    function startEdit(tool) {
        const file = (tool.scriptPath || '').split(/[\\/]/).pop();

        if (!file) {
            window.Harness.toast('这个工具没有对应的脚本文件', 'error');
            return;
        }

        local.editor = {
            file: file,
            source: '',
            language: /\.lua$/i.test(file) ? 'lua' : 'javascript',
            error: null, saving: false, loading: true, isNew: false
        };
        window.Harness.render();

        window.Harness.call('scripttool.detail', { file: file })
            .then(function (detail) {
                if (!local.editor || local.editor.file !== file) {
                    return;
                }

                local.editor.source = detail.source;
                local.editor.loading = false;
                window.Harness.render();
            })
            .catch(function (error) {
                if (!local.editor || local.editor.file !== file) {
                    return;
                }

                local.editor.loading = false;
                local.editor.error = (error && error.message) || String(error);
                window.Harness.render();
            });
    }

    function cancelEditor() {
        local.editor = null;
        window.Harness.render();
    }

    function saveScript() {
        const editor = local.editor;

        if (!editor || editor.saving || editor.loading) {
            return;
        }

        editor.saving = true;
        editor.error = null;
        window.Harness.render();

        window.Harness.call('scripttool.save', {
            file: editor.file || '',
            language: editor.language || 'javascript',
            source: editor.source
        })
            .then(function (result) {
                if (local.editor !== editor) {
                    return;
                }

                local.editor = null;
                local.data = null;

                const first = (result && result.tools && result.tools[0]) ? result.tools[0].name : null;

                if (first) {
                    local.selected = first;
                }

                window.Harness.toast('脚本已保存：' + ((result && result.file) || editor.file), 'ok');
                load(true);
            })
            .catch(function (error) {
                if (local.editor !== editor) {
                    return;
                }

                editor.saving = false;
                editor.error = (error && error.message) || String(error);
                window.Harness.render();
            });
    }

    function deleteScript(tool) {
        if (local.confirmDelete !== tool.name) {
            local.confirmDelete = tool.name;
            window.Harness.render();
            return;
        }

        const file = (tool.scriptPath || '').split(/[\\/]/).pop();

        local.confirmDelete = null;

        window.Harness.call('scripttool.delete', { file: file })
            .then(function (result) {
                window.Harness.toast('已删除脚本：' + result.file, 'ok');
                local.data = null;
                local.selected = null;
                local.editor = null;
                load(true);
            })
            .catch(function (error) {
                window.Harness.fail(error);
                window.Harness.render();
            });
    }

    function renderScriptEditor() {
        const editor = local.editor;
        const language = editor.language === 'lua' ? 'lua' : 'javascript';

        const textarea = el('textarea', {
            class: 'script-editor-input',
            spellcheck: 'false',
            placeholder: language === 'lua'
                ? '-- 在这里编写 Lua 工具函数（--- 注释 + ---@param）'
                : '// 在这里编写 JavaScript 工具函数（/** ... */ JSDoc）'
        });

        textarea.value = editor.source;
        textarea.addEventListener('input', function () {
            editor.source = textarea.value;
        });

        const selector = el('select', { id: 'scriptLanguage', class: 'script-language', title: '脚本语言' }, [
            el('option', { value: 'javascript', selected: language === 'javascript' }, ['JavaScript']),
            el('option', { value: 'lua', selected: language === 'lua' }, ['Lua'])
        ]);

        selector.addEventListener('change', function () {
            const next = selector.value === 'lua' ? 'lua' : 'javascript';

            editor.language = next;

            // 只有内容还是模板时才替换，避免覆盖用户已经写好的代码
            const wasTemplate = Object.keys(SCRIPT_TEMPLATES).some(function (key) {
                return editor.source === SCRIPT_TEMPLATES[key];
            });

            if (wasTemplate) {
                editor.source = SCRIPT_TEMPLATES[next];
            }

            window.Harness.render();
        });

        const header = el('div', { class: 'view-header' }, [
            el('div', { class: 'view-title' }, [
                el('h1', { text: editor.isNew ? '新建脚本工具' : '编辑 ' + editor.file }),
                el('span', {
                    class: 'sub',
                    text: editor.isNew
                        ? '保存后按 JSDoc / LuaDoc 自动注册'
                        : (language === 'lua' ? 'Lua · 保存后立即重新加载' : 'JavaScript · 保存后立即重新加载')
                })
            ]),
            el('div', { class: 'view-actions' }, [
                editor.isNew
                    ? selector
                    : el('span', { class: 'chip chip-outline', text: language === 'lua' ? 'Lua' : 'JavaScript' }),
                el('button', {
                    class: 'btn btn-sm', text: '取消',
                    onclick: function () { cancelEditor(); }
                }),
                el('button', {
                    class: 'btn btn-sm btn-primary',
                    text: editor.saving ? '保存中…' : '保存',
                    disabled: editor.saving || editor.loading,
                    onclick: function () { saveScript(); }
                })
            ])
        ]);

        const body = el('div', { class: 'script-editor' }, [
            editor.error ? el('p', { class: 'preview-note script-editor-error', text: editor.error }) : null,
            editor.loading ? el('p', { class: 'preview-note', text: '正在读取脚本…' }) : null,
            el('p', {
                class: 'inline-hint',
                text: '工具名 = 顶层函数名；说明与参数来自 JSDoc（/** @param */）或 LuaDoc（---@param name type）。' +
                    '脚本在宿主进程内运行，JavaScript 可用 fs / path / Buffer，Lua 可用 io / os，二者都可读 harness.workspace；' +
                    '权限与工作台相同，请只保存可信代码。'
            }),
            textarea
        ]);

        return el('div', { class: 'editor-body' }, [header, body]);
    }

    function toggle(name, enabled) {
        const H = window.Harness;
        const tool = find(name);

        H.call('tool.set', { name: name, enabled: enabled })
            .then(function (result) {
                H.toast((enabled ? '已启用 ' : '已禁用 ') + name + (result.applied ? '，下一轮生效' : '，本轮结束后生效'), 'ok');

                // 就地更新，保持树的展开状态与右侧详情不闪回
                if (tool) {
                    tool.enabled = result.enabled;
                }

                return H.refresh();
            })
            .then(function () { load(true); })
            .catch(H.fail);
    }

    function emptyState(title, detail) {
        return el('div', { class: 'empty-state' }, [
            el('h2', { text: title }),
            el('p', { class: 'muted', text: detail })
        ]);
    }

    // ==================================================================
    // 事件
    // ==================================================================

    function handleEvent(name, payload) {
        if (name === 'app.status' && payload &&
            (payload.reason === 'tool.changed' || payload.reason === 'scripttool.changed')) {
            // 保持树的展开状态：只重新拉一次目录，不重置成空缓存
            load(true);
        }

        return false;
    }

    window.HarnessViews.tools = {
        renderSidebar: renderSidebar,
        renderEditor: renderEditor,
        handleEvent: handleEvent,
        reset: function () {
            local.query = '';
        },
        invalidate: invalidate
    };
})();
