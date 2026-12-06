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
        error: null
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

        // 工作区换了：缓存目录立刻作废
        if (local.data && local.data.workspace !== state.workspace.path) {
            local.data = null;
            local.selected = null;
        }

        load(false);

        host.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: '工具 / Tools' }),
            el('span', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button',
                    title: '重新读取工具目录',
                    onclick: function () { load(true); }
                }, [el('span', { text: '⟳' })])
            ])
        ]));

        const search = el('input', {
            type: 'search',
            placeholder: '搜索工具名 / 说明…',
            value: local.query
        });

        search.addEventListener('input', function () {
            local.query = search.value;
            window.Harness.renderSidebar();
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
            const items = filtered();
            const groups = local.data.groups || [];
            const ask = isAskMode();
            let rendered = 0;

            groups.forEach(function (group) {
                const inGroup = items.filter(function (tool) { return tool.category === group; });

                if (inGroup.length === 0) {
                    return;
                }

                content.appendChild(el('div', { class: 'group-caption', text: group }));

                inGroup.forEach(function (tool) {
                    rendered += 1;
                    content.appendChild(renderRow(tool, ask));
                });
            });

            if (rendered === 0) {
                content.appendChild(el('p', { class: 'sidebar-note', text: '没有匹配的工具' }));
            }
        }

        host.appendChild(content);

        if (local.data) {
            host.appendChild(el('p', { class: 'sidebar-note' }, [
                el('span', { text: local.data.enabledCount + ' / ' + local.data.total + ' 已启用 · 当前模式生效 ' + local.data.effectiveCount + ' 个' }),
                el('br'),
                el('span', { text: '设置保存在 ' + (state.workspace.path || '') + '\\.harness\\tools.json' })
            ]));
        }
    }

    function renderRow(tool, ask) {
        const active = local.selected === tool.name;

        return el('div', {
            class: 'list-item' + (active ? ' active' : ''),
            title: tool.summary || tool.name,
            onclick: function () {
                local.selected = tool.name;
                window.Harness.render();
            }
        }, [
            el('div', { class: 'list-item-main' }, [
                el('span', { class: 'list-item-title', text: tool.name }),
                tool.enabled ? null : el('span', { class: 'chip chip-warn', text: '已禁用' }),
                ask && !tool.readonlySafe ? el('span', { class: 'chip chip-err', text: '问答不可用' }) : null,
                tool.destructive && tool.enabled ? el('span', { class: 'chip', text: '写/执行' }) : null
            ]),
            el('div', { class: 'list-item-meta' }, [
                el('span', { text: tool.source === 'sandbox' ? '沙盒' : tool.source === 'skill' ? '技能' : '工作台' }),
                el('span', { text: (tool.parameters || []).length + ' 个参数' })
            ])
        ]);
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
            el('p', { class: 'muted', text: '这里列出当前工作区沙盒注册的全部 function tool。关闭某个工具后，下一轮请求里模型就看不到它。' }),
            el('div', { class: 'stat-grid' }, [
                statCard('已启用', num(data.enabledCount), '工作区设置'),
                statCard('目录总数', num(data.total), '沙盒 + 技能 + 工作台'),
                statCard('当前模式生效', num(data.effectiveCount), data.modeLabel + '模式'),
                statCard('会话模式', data.modeLabel || '标准', data.modeDescription || '')
            ]),
            el('p', { class: 'inline-hint', text: '提示：写文件 / 执行命令 / 外网访问类工具默认关闭，需要在这里手动打开；打开后仍会经过沙盒权限弹窗。' })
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
        const header = el('div', { class: 'detail-header' }, [
            el('div', {}, [
                el('h2', { class: 'section-title', text: tool.name }),
                el('div', { class: 'tag-row' }, [
                    el('span', { class: 'tag', text: tool.category }),
                    el('span', { class: 'chip chip-outline', text: tool.source === 'sandbox' ? '沙盒工具' : tool.source === 'skill' ? '技能工具' : '工作台工具' }),
                    tool.destructive ? el('span', { class: 'chip chip-warn', text: '会写文件 / 执行代码' }) : null,
                    tool.readonlySafe ? el('span', { class: 'chip chip-ok', text: '问答模式可用' }) : el('span', { class: 'chip chip-err', text: '问答模式不可用' }),
                    ask && !tool.effective ? el('span', { class: 'chip chip-err', text: '当前模式未注册' }) : null
                ])
            ]),
            tool.togglable ? renderSwitch(tool) : el('span', { class: 'chip chip-outline', text: '由所属插件控制' })
        ]);

        const body = [
            header,
            el('p', { class: 'tool-summary', text: tool.summary || '（没有说明）' }),
            el('h3', { class: 'section-title', text: '参数' }),
            renderParameters(tool),
            el('p', { class: 'inline-hint', text: '工具名与参数说明直接来自工具方法上的注解脱，和真正发给模型的 schema 同源。' })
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

    function toggle(name, enabled) {
        const H = window.Harness;

        H.call('tool.set', { name: name, enabled: enabled })
            .then(function (result) {
                H.toast((enabled ? '已启用 ' : '已禁用 ') + name + (result.applied ? '，下一轮生效' : '，本轮结束后生效'), 'ok');
                local.data = null;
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
        if (name === 'app.status' && payload && payload.reason === 'tool.changed') {
            invalidate();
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
