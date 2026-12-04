/* ==========================================================================
   logs.js —— 工具调用历史：日志会话、分页记录、详情抽屉、权限事件
   --------------------------------------------------------------------------
   数据全部来自磁盘：.harness\toolcalls\<runId>\ 与 .harness\llm-sessions\<runId>\
   —— 进程重启、切换会话都不会丢失。
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;

    const state = {
        loaded: false,
        tool: [],
        llm: [],
        runs: [],
        kind: 'toolcalls',
        sessionId: null,
        open: null,
        records: null,
        offset: 0,
        limit: 100,
        filter: { tool: null, status: null, keyword: '' }
    };

    let drawer = null;

    // ==================================================================
    // 侧边栏
    // ==================================================================

    function renderSidebar(appState, host) {
        D.clear(host);

        host.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: '工具调用历史' }),
            el('span', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button', title: '重新扫描日志目录',
                    onclick: function () { reloadSessions(true); }
                }, [el('span', { text: '⟳' })])
            ])
        ]));

        const content = el('div', { class: 'sidebar-content' });

        if (!appState.workspace || !appState.workspace.path) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '打开工作区后才能查看工具调用日志。' }));
            host.appendChild(content);
            return;
        }

        if (!state.loaded) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '正在读取日志…' }));
            host.appendChild(content);
            ensureSessions();
            return;
        }

        const tools = state.tool || [];
        const llms = state.llm || [];

        content.appendChild(el('div', {
            class: 'sidebar-header', style: { paddingTop: '2px' }
        }, [el('span', { text: '工具运行 · ' + tools.length })]));

        if (tools.length === 0) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '还没有工具调用记录。执行一次技能脚本后这里会出现日志。' }));
        }

        tools.forEach(function (session) {
            content.appendChild(renderSessionRow(session, 'toolcalls'));
        });

        content.appendChild(el('div', {
            class: 'sidebar-header', style: { paddingTop: '12px' }
        }, [el('span', { text: 'LLM 会话日志 · ' + llms.length })]));

        llms.forEach(function (session) {
            content.appendChild(renderSessionRow(session, 'llm-sessions'));
        });

        host.appendChild(content);
    }

    function renderSessionRow(session, kind) {
        const active = state.sessionId === session.sessionId && state.kind === kind;
        const isCurrent = (state.runs || []).indexOf(session.sessionId) >= 0;
        const summary = session.summary || {};

        const meta = kind === 'toolcalls'
            ? (session.totalCalls || 0) + ' 次调用 · ' + (session.permissionEvents || 0) + ' 次授权'
            : (session.turns || 0) + ' 轮对话';

        return el('div', {
            class: 'list-item' + (active ? ' active' : ''),
            title: session.sessionId,
            onclick: function () { selectSession(session.sessionId, kind); }
        }, [
            el('div', { class: 'list-item-main' }, [
                el('span', { class: 'list-item-title mono', text: session.sessionId }),
                isCurrent ? el('span', { class: 'chip chip-accent', text: '本会话' }) : null
            ]),
            el('div', { class: 'list-item-meta' }, [
                el('span', { text: meta }),
                el('span', { text: '· ' + D.fmtRelative(summary.startedUtc || session.lastWrite) })
            ])
        ]);
    }

    // ==================================================================
    // 主编辑区
    // ==================================================================

    function renderEditor(appState, host) {
        D.clear(host);

        if (!appState.workspace || !appState.workspace.path) {
            host.appendChild(el('div', { class: 'empty-state' }, [
                el('h2', { text: '先打开一个工作区' }),
                el('p', { class: 'muted', text: '工具调用日志存放在工作区的 .harness\\toolcalls 目录下。' })
            ]));
            return;
        }

        if (!state.sessionId) {
            host.appendChild(el('div', { class: 'empty-state' }, [
                el('h2', { text: '选择一次运行查看调用记录' }),
                el('p', {
                    class: 'muted',
                    text: '每次重建运行时（切换会话 / 档位 / 模型）都会产生一个新的日志会话，左侧按时间倒序列出。'
                })
            ]));
            return;
        }

        const view = el('div', { class: 'editor-body' });

        const header = el('div', { class: 'view-header' }, [
            el('div', { class: 'view-title' }, [
                el('h1', { text: '工具调用历史' }),
                el('span', { class: 'sub mono', text: state.sessionId })
            ]),
            el('div', { class: 'view-actions' }, [
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    onclick: function () { showRawFile('tool-calls.json'); }
                }, ['原始 JSON']),
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    onclick: function () { showPermissions(); }
                }, ['权限事件' + (state.open && (state.open.permissions || []).length > 0
                    ? ' (' + state.open.permissions.length + ')' : '')]),
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    onclick: function () { reloadRecords(); }
                }, ['刷新'])
            ])
        ]);

        view.appendChild(header);
        view.appendChild(renderFilters());
        view.appendChild(renderRecords());

        host.appendChild(view);
    }

    function renderFilters() {
        const bar = el('div', { class: 'filter-bar' });

        bar.appendChild(el('span', { class: 'faint', style: { marginRight: '4px' }, text: '状态' }));

        [['', '全部'], ['ok', '成功'], ['denied', '被拒绝'], ['error', '失败'], ['failed', '异常']].forEach(function (pair) {
            const value = pair[0];
            const active = (state.filter.status || '') === value;

            bar.appendChild(el('button', {
                class: 'filter-chip' + (active ? ' active' : ''),
                onclick: function () {
                    state.filter.status = value || null;
                    state.offset = 0;
                    reloadRecords();
                }
            }, [pair[1]]));
        });

        const tools = (state.records && state.records.tools) || [];

        if (tools.length > 0) {
            bar.appendChild(el('span', { class: 'faint', style: { margin: '0 4px 0 12px' }, text: '工具' }));

            tools.forEach(function (tool) {
                const active = state.filter.tool === tool.name;

                bar.appendChild(el('button', {
                    class: 'filter-chip' + (active ? ' active' : ''),
                    onclick: function () {
                        state.filter.tool = active ? null : tool.name;
                        state.offset = 0;
                        reloadRecords();
                    }
                }, [tool.name + ' · ' + tool.count]));
            });
        }

        const keyword = el('input', {
            type: 'search',
            placeholder: '搜索参数或结果…',
            value: state.filter.keyword || '',
            style: { width: '200px', marginLeft: 'auto', height: '22px', fontSize: '12px' },
            onkeydown: function (event) {
                if (event.key === 'Enter') {
                    state.filter.keyword = event.target.value.trim();
                    state.offset = 0;
                    reloadRecords();
                }
            }
        });

        bar.appendChild(keyword);

        return bar;
    }

    function renderRecords() {
        const wrap = el('div', { class: 'scroll-area' });

        if (!state.records) {
            wrap.appendChild(el('div', { class: 'empty-state' }, [
                el('div', { class: 'pulse' }),
                el('p', { class: 'muted', text: '正在读取记录…' })
            ]));
            return wrap;
        }

        const rows = state.records.records || [];
        const total = state.records.total || 0;

        if (rows.length === 0) {
            wrap.appendChild(el('div', { class: 'empty-state' }, [
                el('h2', { text: '没有匹配的调用记录' }),
                el('p', { class: 'muted', text: '试着清空筛选条件，或者先让模型执行一个技能脚本。' })
            ]));
            return wrap;
        }

        const table = el('table', { class: 'grid' }, [
            el('thead', {}, [
                el('tr', {}, [
                    el('th', { text: '#' }),
                    el('th', { text: '时间' }),
                    el('th', { text: '工具' }),
                    el('th', { text: '状态' }),
                    el('th', { class: 'col-optional', text: '耗时' }),
                    el('th', { class: 'col-optional', text: '结果' }),
                    el('th', { text: '结果预览' })
                ])
            ])
        ]);

        const tbody = el('tbody', {});

        rows.forEach(function (record) {
            const status = record.status || 'ok';

            tbody.appendChild(el('tr', {
                onclick: function () { showRecord(record.seq); }
            }, [
                el('td', { class: 'num', text: String(record.seq || '') }),
                el('td', { class: 'nowrap', text: D.fmtTime(record.timestampLocal || record.timestampUtc) }),
                el('td', { class: 'mono', text: record.tool || record.originalName || '—' }),
                el('td', {}, [el('span', { class: 'status-tag ' + status, text: status })]),
                el('td', { class: 'num col-optional', text: D.fmtDuration(record.durationMs) }),
                el('td', { class: 'num col-optional', text: D.fmtNumber(record.resultLength || 0) }),
                el('td', {
                    class: 'wrap faint',
                    text: D.truncate(D.firstLine(record.resultPreview || record.errorMessage || ''), 140)
                })
            ]));
        });

        table.appendChild(tbody);

        wrap.appendChild(el('div', { style: { padding: '10px 16px 0' } }, [
            el('div', { class: 'table-wrap', style: { maxHeight: 'calc(100vh - 260px)' } }, [table])
        ]));

        // 分页
        const from = total === 0 ? 0 : state.offset + 1;
        const to = Math.min(state.offset + rows.length, total);

        const pager = el('div', {
            class: 'form-actions',
            style: { padding: '10px 16px 16px', justifyContent: 'space-between', marginTop: '0' }
        }, [
            el('span', { class: 'inline-hint', text: '共 ' + total + ' 条，当前 ' + from + '–' + to }),
            el('div', { class: 'view-actions' }, [
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    disabled: state.offset <= 0,
                    onclick: function () {
                        state.offset = Math.max(0, state.offset - state.limit);
                        reloadRecords();
                    }
                }, ['上一页']),
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    disabled: to >= total,
                    onclick: function () {
                        state.offset += state.limit;
                        reloadRecords();
                    }
                }, ['下一页'])
            ])
        ]);

        wrap.appendChild(pager);

        return wrap;
    }

    // ==================================================================
    // 操作
    // ==================================================================

    function ensureSessions() {
        if (state.loaded) {
            return;
        }

        reloadSessions(false);
    }

    function reloadSessions(redraw) {
        const H = window.Harness;

        if (!H.state.workspace || !H.state.workspace.path) {
            return;
        }

        H.call('log.sessions', {})
            .then(function (data) {
                state.tool = data.tool || [];
                state.llm = data.llm || [];
                state.runs = data.runs || [];
                state.loaded = true;

                if (!state.sessionId && state.tool.length > 0) {
                    state.sessionId = state.tool[0].sessionId;
                    state.kind = 'toolcalls';

                    return loadSession();
                }

                H.render();
            })
            .catch(H.fail);
    }

    function selectSession(sessionId, kind) {
        if (state.sessionId === sessionId && state.kind === kind) {
            return;
        }

        state.sessionId = sessionId;
        state.kind = kind;
        state.offset = 0;
        state.filter = { tool: null, status: null, keyword: '' };
        state.records = null;

        loadSession();
    }

    function loadSession() {
        const H = window.Harness;

        H.render();

        return H.call('log.open', { sessionId: state.sessionId, kind: state.kind })
            .then(function (data) {
                state.open = data;
                H.render();

                if (state.kind === 'toolcalls') {
                    return reloadRecords();
                }

                return null;
            })
            .catch(H.fail);
    }

    function reloadRecords() {
        const H = window.Harness;

        if (!state.sessionId || state.kind !== 'toolcalls') {
            return Promise.resolve();
        }

        return H.call('log.records', {
            sessionId: state.sessionId,
            offset: state.offset,
            limit: state.limit,
            tool: state.filter.tool,
            status: state.filter.status,
            keyword: state.filter.keyword
        })
            .then(function (data) {
                state.records = data;
                H.render();
            })
            .catch(H.fail);
    }

    // ==================================================================
    // 详情抽屉
    // ==================================================================

    function closeDrawer() {
        if (drawer) {
            drawer.backdrop.remove();
            drawer.panel.remove();
            drawer = null;
        }
    }

    function openDrawer(title, tabs, renderTab) {
        closeDrawer();

        const backdrop = el('div', { class: 'drawer-backdrop', onclick: closeDrawer });
        const panel = el('div', { class: 'drawer' });

        const header = el('div', { class: 'drawer-header' }, [
            el('h2', { text: title }),
            el('button', { class: 'icon-button', title: '关闭', onclick: closeDrawer }, [el('span', { text: '✕' })])
        ]);

        const tabBar = el('div', { class: 'drawer-tabs' });
        const body = el('div', { class: 'drawer-body' });

        let active = tabs.length > 0 ? tabs[0].id : null;

        function paint() {
            D.clear(tabBar);
            D.clear(body);

            tabs.forEach(function (tab) {
                tabBar.appendChild(el('button', {
                    class: 'tab' + (tab.id === active ? ' active' : ''),
                    onclick: function () {
                        active = tab.id;
                        paint();
                    }
                }, [tab.label]));
            });

            const node = renderTab(active);

            if (node) {
                body.appendChild(node);
            }
        }

        panel.appendChild(header);
        panel.appendChild(tabBar);
        panel.appendChild(body);

        document.body.appendChild(backdrop);
        document.body.appendChild(panel);

        drawer = { backdrop: backdrop, panel: panel };

        paint();
    }

    function showRecord(seq) {
        const H = window.Harness;

        H.call('log.record', { sessionId: state.sessionId, seq: seq })
            .then(function (record) {
                if (!record) {
                    H.toast('这条记录已经不存在了（可能被刷新）', 'error');
                    return;
                }

                renderRecordDrawer(record);
            })
            .catch(H.fail);
    }

    function renderRecordDrawer(record) {
        const tabs = [
            { id: 'overview', label: '概览' },
            { id: 'arguments', label: '参数' },
            { id: 'result', label: '结果' },
            { id: 'raw', label: '原始 JSON' }
        ];

        openDrawer((record.tool || 'tool') + ' #' + record.seq, tabs, function (tab) {
            if (tab === 'overview') {
                return el('dl', { class: 'definition-list' }, [
                    el('dt', { text: '工具' }), el('dd', { class: 'mono', text: record.tool || '—' }),
                    el('dt', { text: '来源' }), el('dd', { text: record.source || '—' }),
                    el('dt', { text: '状态' }), el('dd', {}, [el('span', { class: 'status-tag ' + (record.status || 'ok'), text: record.status || 'ok' })]),
                    el('dt', { text: '耗时' }), el('dd', { text: D.fmtDuration(record.durationMs) }),
                    el('dt', { text: '开始时间' }), el('dd', { text: record.timestampLocal || record.timestampUtc || '—' }),
                    el('dt', { text: '线程' }), el('dd', { text: (record.threadId || '') + ' ' + (record.threadName || '') }),
                    el('dt', { text: '沙盒策略' }), el('dd', { text: record.securityPolicy || '—' }),
                    el('dt', { text: '工作区' }), el('dd', { class: 'mono wrap', text: record.workspace || '—' }),
                    el('dt', { text: '结果长度' }), el('dd', { text: D.fmtNumber(record.resultLength || 0) + ' 字符' }),
                    el('dt', { text: '异常' }), el('dd', { class: 'wrap', text: record.errorType ? (record.errorType + ': ' + record.errorMessage) : '—' })
                ]);
            }

            if (tab === 'arguments') {
                const box = el('div', {});
                const parameters = record.parameters || [];

                if (parameters.length > 0) {
                    const table = el('table', { class: 'grid' }, [
                        el('thead', {}, [
                            el('tr', {}, [
                                el('th', { text: '参数' }),
                                el('th', { text: '类型' }),
                                el('th', { text: '必填' }),
                                el('th', { text: '来源' }),
                                el('th', { text: '值' })
                            ])
                        ])
                    ]);

                    const tbody = el('tbody', {});

                    parameters.forEach(function (parameter) {
                        tbody.appendChild(el('tr', {}, [
                            el('td', { class: 'mono', text: parameter.name }),
                            el('td', { text: parameter.type || '—' }),
                            el('td', { text: parameter.required ? '是' : '否' }),
                            el('td', { text: parameter.origin || '—' }),
                            el('td', { class: 'mono wrap', text: D.truncate(parameter.value || '', 400) })
                        ]));
                    });

                    table.appendChild(tbody);
                    box.appendChild(el('div', { class: 'table-wrap', style: { marginBottom: '12px' } }, [table]));
                }

                const args = record.arguments || {};
                const keys = Object.keys(args);

                box.appendChild(el('div', { class: 'section-title' }, [el('span', { text: '模型实际发送的参数' })]));

                if (keys.length === 0) {
                    box.appendChild(el('p', { class: 'muted', text: '这次调用没有参数。' }));
                } else {
                    const grid = el('div', { class: 'tool-args' });

                    keys.forEach(function (key) {
                        grid.appendChild(el('span', { class: 'key', text: key }));
                        grid.appendChild(el('pre', { class: 'tool-result', text: String(args[key]) }));
                    });

                    box.appendChild(grid);
                }

                if ((record.missingRequired || []).length > 0) {
                    box.appendChild(el('div', { class: 'chip chip-err', style: { marginTop: '10px' }, text: '缺少必填参数：' + record.missingRequired.join(', ') }));
                }
                if ((record.unknownArguments || []).length > 0) {
                    box.appendChild(el('div', { class: 'chip chip-warn', style: { marginTop: '10px' }, text: '多余参数：' + record.unknownArguments.join(', ') }));
                }

                return box;
            }

            if (tab === 'result') {
                const box = el('div', {});

                if (record.errorStackTrace) {
                    box.appendChild(el('div', { class: 'section-title' }, [el('span', { text: '异常堆栈' })]));
                    box.appendChild(el('pre', { class: 'tool-result', text: record.errorStackTrace }));
                }

                box.appendChild(el('div', { class: 'section-title' }, [el('span', { text: '完整结果' })]));

                if (record.resultPayloadFile) {
                    box.appendChild(el('p', {
                        class: 'inline-hint',
                        text: '结果过长，已溢出到 ' + record.resultPayloadFile + '（下方先展示预览）。'
                    }));

                    const holder = el('div', {});
                    box.appendChild(holder);

                    window.Harness.call('log.payload', {
                        sessionId: state.sessionId,
                        name: record.resultPayloadFile,
                        offset: 0,
                        limit: 60000
                    }).then(function (payload) {
                        holder.appendChild(el('pre', { class: 'tool-result', text: payload.text }));
                        holder.appendChild(el('p', {
                            class: 'inline-hint',
                            text: '共 ' + D.fmtNumber(payload.totalLength) + ' 字符，当前显示 ' + payload.text.length
                        }));
                    }).catch(function (error) {
                        holder.appendChild(el('div', { class: 'chip chip-err', text: error.message }));
                    });
                } else {
                    box.appendChild(el('pre', {
                        class: 'tool-result',
                        text: record.result || record.resultPreview || '（空结果）'
                    }));
                }

                return box;
            }

            const text = JSON.stringify(record, null, 2);

            return el('pre', { class: 'tool-result', style: { maxHeight: 'none' }, text: text });
        });
    }

    function showPermissions() {
        const permissions = (state.open && state.open.permissions) || [];

        openDrawer('权限事件 · ' + (state.sessionId || ''), [
            { id: 'list', label: '事件 (' + permissions.length + ')' }
        ], function () {
            if (permissions.length === 0) {
                return el('div', { class: 'empty-state' }, [
                    el('p', { class: 'muted', text: '这次运行没有触发任何权限询问（可能是 Readonly 直接拒绝，或 FullControls 直接放行）。' })
                ]);
            }

            const table = el('table', { class: 'grid' }, [
                el('thead', {}, [
                    el('tr', {}, [
                        el('th', { text: '#' }),
                        el('th', { text: '操作' }),
                        el('th', { text: '结果' }),
                        el('th', { text: '目标' }),
                        el('th', { text: '原因' })
                    ])
                ])
            ]);

            const tbody = el('tbody', {});

            permissions.forEach(function (item) {
                tbody.appendChild(el('tr', {}, [
                    el('td', { class: 'num', text: String(item.seq || '') }),
                    el('td', { text: item.operation || '—' }),
                    el('td', {}, [
                        el('span', {
                            class: 'status-tag ' + (item.granted ? 'ok' : 'denied'),
                            text: item.granted ? '允许' : '拒绝'
                        })
                    ]),
                    el('td', { class: 'mono wrap', text: item.target || '—' }),
                    el('td', { class: 'wrap faint', text: item.reason || '—' })
                ]));
            });

            table.appendChild(tbody);

            return el('div', { class: 'table-wrap' }, [table]);
        });
    }

    function showRawFile(name) {
        window.Harness.call('log.raw', {
            sessionId: state.sessionId,
            name: name,
            kind: state.kind
        }).then(function (data) {
            openDrawer(name, [{ id: 'raw', label: name }], function () {
                return el('div', {}, [
                    el('p', { class: 'inline-hint', text: D.fmtBytes(data.size) + (data.truncated ? '（已截断）' : '') }),
                    el('pre', { class: 'tool-result', style: { maxHeight: 'none' }, text: data.text })
                ]);
            });
        }).catch(window.Harness.fail);
    }

    window.HarnessViews = window.HarnessViews || {};
    window.HarnessViews.logs = {
        renderSidebar: renderSidebar,
        renderEditor: renderEditor,
        handleEvent: function () { return false; },
        reset: function () {
            state.loaded = false;
            state.sessionId = null;
            state.open = null;
            state.records = null;
            state.offset = 0;
            closeDrawer();
        },
        closeDrawer: closeDrawer
    };
})();
