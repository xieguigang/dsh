/* ==========================================================================
   chat.js —— 会话视图：消息流、思考折叠、工具卡片、输入区、实时流式输出
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const MD = window.HarnessMarkdown;
    const el = D.el;

    /** 正在流式输出的临时状态（不进入 app 的持久状态）。 */
    const live = {
        active: false,
        think: '',
        output: '',
        tools: [],
        nodes: null,
        drawer: null
    };

    let pendingRender = null;

    /** 左侧栏目录（TOC）缓存：按会话 id 惰性加载，切换会话时失效。 */
    const toc = {
        sessionId: null,
        turns: [],
        loading: false
    };

    function policyLabel(policy) {
        switch (policy) {
            case 'Readonly': return '只读';
            case 'FullControls': return '完全控制';
            default: return '询问';
        }
    }

    function statusLabel(status) {
        switch (status) {
            case 'ok': return '成功';
            case 'denied': return '被拒绝';
            case 'failed': return '异常';
            case 'error': return '失败';
            default: return status || '完成';
        }
    }

    // ==================================================================
    // 侧边栏
    // ==================================================================

    function renderSidebar(state, host) {
        D.clear(host);

        const sessions = state.sessions || [];
        const currentId = state.session && state.session.sessionId;
        const sessionSection = el('div', { class: 'sidebar-section grow' });

        sessionSection.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: '会话 / Sessions' }),
            el('span', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button', title: '新建会话',
                    onclick: function () { createSession(); }
                }, [el('span', { text: '+' })])
            ])
        ]));

        const content = el('div', { class: 'sidebar-content' });

        if (!state.workspace || !state.workspace.path) {
            content.appendChild(el('p', {
                class: 'sidebar-note',
                text: '还没有打开工作区。选择一个文件夹后，工作台会在其中建立 .harness 目录来存放会话与日志。'
            }));
        } else if (sessions.length === 0) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '这个工作区还没有会话记录。' }));
        } else {
            sessions.forEach(function (session) {
                const active = session.id === currentId;

                const row = el('div', {
                    class: 'list-item' + (active ? ' active' : ''),
                    title: session.title || session.id,
                    onclick: function () { switchSession(session.id); }
                }, [
                    el('div', { class: 'list-item-main' }, [
                        el('span', { class: 'list-item-title', text: session.title || '未命名会话' }),
                        el('span', { class: 'list-item-actions' }, [
                            el('button', {
                                class: 'icon-button', title: '重命名',
                                onclick: function (ev) { ev.stopPropagation(); renameSession(session); }
                            }, [el('span', { text: '✎' })]),
                            el('button', {
                                class: 'icon-button', title: '删除（移入回收目录）',
                                onclick: function (ev) { ev.stopPropagation(); deleteSession(session); }
                            }, [el('span', { text: '🗑' })])
                        ])
                    ]),
                    el('div', { class: 'list-item-meta' }, [
                        el('span', { text: D.fmtRelative(session.updatedAt) }),
                        el('span', { text: '· ' + (session.messageCount || 0) + ' 条' }),
                        el('span', { text: '· ' + policyLabel(session.security) })
                    ])
                ]);

                content.appendChild(row);
            });
        }

        sessionSection.appendChild(content);
        host.appendChild(sessionSection);

        host.appendChild(renderOutline(state));

        if (state.workspace && state.workspace.path) {
            const harness = state.workspace.harness || {};

            host.appendChild(el('div', { class: 'sidebar-note' }, [
                el('div', { text: '工具运行 ' + (harness.toolRuns || 0) + ' 次 · LLM 日志 ' + (harness.llmRuns || 0) + ' 份' }),
                el('div', {
                    class: 'status-item clickable', style: { marginTop: '4px' },
                    text: '打开 .harness 目录',
                    onclick: function () { window.Harness.call('workspace.reveal', { target: 'harness' }).catch(window.Harness.fail); }
                })
            ]));
        }
    }

    // ==================================================================
    // 左侧栏目录（TOC）
    // ==================================================================

    function renderOutline(state) {
        const section = el('div', { class: 'sidebar-section outline', id: 'outlineSection' });

        section.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: '目录 / Outline' }),
            el('span', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button', title: '重新读取目录',
                    onclick: function () { loadToc(true); }
                }, [el('span', { text: '⟳' })])
            ])
        ]));

        const content = el('div', { class: 'sidebar-content' });

        if (!state.session || !state.session.sessionId) {
            content.appendChild(el('p', { class: 'sidebar-note', text: '还没有会话。' }));
        } else {
            if (toc.sessionId !== state.session.sessionId) {
                loadToc(false);
            }

            if (toc.loading && toc.turns.length === 0) {
                content.appendChild(el('p', { class: 'sidebar-note', text: '正在读取目录…' }));
            } else if (toc.turns.length === 0) {
                content.appendChild(el('p', {
                    class: 'sidebar-note',
                    text: '本会话还没有目录。每次回答结束后会自动生成一条。'
                }));
            } else {
                toc.turns.forEach(function (entry) {
                    content.appendChild(el('div', {
                        class: 'list-item outline-item',
                        title: entry.question || entry.title || '',
                        onclick: function () { scrollToTurn(entry.turn); }
                    }, [
                        el('div', { class: 'list-item-main' }, [
                            el('span', { class: 'outline-turn', text: '第 ' + entry.turn + ' 轮' }),
                            el('span', { class: 'list-item-title', text: entry.title || '（未命名）' })
                        ]),
                        el('div', { class: 'list-item-meta' }, [
                            el('span', { text: entry.source === 'llm' ? '摘要' : '占位' }),
                            el('span', { text: D.fmtTime(entry.at) })
                        ])
                    ]));
                });
            }
        }

        section.appendChild(content);

        return section;
    }

    function invalidateToc() {
        toc.sessionId = null;
        toc.turns = [];
        toc.loading = false;
    }

    function loadToc(force) {
        const H = window.Harness;
        const session = H.state.session;

        if (!session || !session.sessionId) {
            invalidateToc();
            return;
        }

        const id = session.sessionId;

        if (!force && toc.sessionId === id) {
            return;
        }

        toc.sessionId = id;
        toc.loading = true;

        H.call('session.turns', { id: id })
            .then(function (data) {
                if (toc.sessionId !== id) {
                    return;
                }

                toc.turns = (data && data.turns) || [];
                toc.loading = false;

                if (H.state.view === 'chat') {
                    H.renderSidebar();
                }
            })
            .catch(function (error) {
                toc.loading = false;
                H.fail(error);
            });
    }

    /** 点击目录跳到对应回合的用户提问（锚点在 user 气泡的 data-turn 上）。 */
    function scrollToTurn(turn) {
        const stream = document.getElementById('chatStream');
        const target = document.querySelector('#chatColumn [data-turn="' + turn + '"]');

        if (!stream) {
            return;
        }

        if (!target) {
            window.Harness.toast('第 ' + turn + ' 轮的消息已不在当前回放窗口', 'error');
            return;
        }

        const rect = target.getBoundingClientRect();
        const streamRect = stream.getBoundingClientRect();

        stream.scrollTop += rect.top - streamRect.top - 12;
    }

    // ==================================================================
    // 主编辑区
    // ==================================================================

    function renderEditor(state, host) {
        D.clear(host);

        if (!state.workspace || !state.workspace.path) {
            host.appendChild(emptyWorkspace());
            return;
        }

        const session = state.session || {};
        const stats = session || {};

        const view = el('div', { class: 'chat-view' });

        // toolbar
        view.appendChild(el('div', { class: 'chat-toolbar' }, [
            el('div', { class: 'chat-toolbar-left' }, [
                el('span', { class: 'title', text: stats.title || '新会话' }),
                el('span', { class: 'chip chip-outline', text: stats.model || '未配置模型' }),
                el('span', {
                    class: 'chip ' + (stats.security === 'FullControls' ? 'chip-warn' : 'chip-accent'),
                    text: '沙盒：' + policyLabel(stats.security)
                }),
                stats.buildError
                    ? el('span', { class: 'chip chip-err', title: stats.buildError, text: '运行时未就绪' })
                    : null
            ]),
            el('div', { class: 'chat-toolbar-right' }, [
                el('button', {
                    class: 'btn btn-sm btn-outline', title: '新建会话',
                    onclick: function () { createSession(); }
                }, ['新会话']),
                el('button', {
                    class: 'btn btn-sm btn-outline', title: '清空当前上下文（磁盘上的消息文件会一并清空）',
                    onclick: function () { clearContext(); }
                }, ['清空上下文']),
                el('button', {
                    class: 'btn btn-sm btn-outline', title: '重新加载会话记录',
                    onclick: function () { window.Harness.reloadTranscript(); }
                }, ['刷新'])
            ])
        ]));

        // 消息流
        const column = el('div', { class: 'chat-column', id: 'chatColumn' });
        const stream = el('div', { class: 'chat-stream', id: 'chatStream' }, [column]);

        view.appendChild(stream);

        renderMessages(state, column);

        // 回到底部
        const jump = el('button', {
            class: 'jump-bottom', hidden: true,
            onclick: function () { scrollToBottom(true); }
        }, ['↓ 回到底部']);

        stream.addEventListener('scroll', function () {
            const distance = stream.scrollHeight - stream.scrollTop - stream.clientHeight;
            jump.hidden = distance < 120;
        });

        view.appendChild(jump);

        // 输入区
        view.appendChild(renderComposer(state));

        host.appendChild(view);

        if (live.active) {
            attachLiveNodes(column);
        }

        setTimeout(function () { scrollToBottom(true); }, 30);
    }

    function emptyWorkspace() {
        const box = el('div', { class: 'empty-state' }, [
            el('div', { class: 'empty-icon' }, [
                el('svg', { viewBox: '0 0 24 24', width: '44', height: '44' }, [
                    el('path', {
                        d: 'M3 6h6l2 2h10v11H3z', fill: 'none', stroke: 'currentColor',
                        'stroke-width': '1.2', 'stroke-linejoin': 'round'
                    })
                ])
            ]),
            el('h2', { text: '先选择一个工作区' }),
            el('p', {
                class: 'muted',
                text: '工作台会把会话记录、工具调用日志与 LLM 日志写入该文件夹下的 .harness 目录；沙盒边界也以它为界。'
            }),
            el('button', {
                class: 'btn btn-primary',
                onclick: function () { window.Harness.chooseWorkspace(); }
            }, ['选择文件夹…'])
        ]);

        return box;
    }

    function renderComposer(state) {
        const session = state.session || {};
        const mode = session.mode || 'Standard';

        const textarea = el('textarea', {
            id: 'chatInput',
            rows: '1',
            placeholder: '描述你的任务…（Enter 发送，Shift+Enter 换行，Esc 停止生成）'
        });

        function autosize() {
            textarea.style.height = 'auto';
            textarea.style.height = Math.min(textarea.scrollHeight, 220) + 'px';
        }

        textarea.addEventListener('input', autosize);
        textarea.addEventListener('keydown', function (event) {
            if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
                event.preventDefault();
                send();
            } else if (event.key === 'Escape' && live.active) {
                event.preventDefault();
                stop();
            }
        });

        const sendButton = el('button', {
            class: 'btn btn-primary', id: 'chatSend',
            onclick: function () { send(); }
        }, ['发送']);

        const stopButton = el('button', {
            class: 'btn btn-outline', hidden: !live.active,
            onclick: function () { stop(); }
        }, ['停止']);

        const usageButton = el('button', {
            class: 'btn btn-outline btn-sm',
            title: '查看 token 用量：本轮、累计与逐请求明细',
            onclick: function () { openUsageDrawer(state); }
        }, ['用量']);

        function send() {
            const text = textarea.value.trim();

            if (!text) {
                return;
            }

            textarea.value = '';
            callSend(text);
        }

        // ---- 工作模式切换 ------------------------------------------------

        function modeButton(value, label, disabled) {
            const attrs = {
                class: 'mode-option' + (mode === value ? ' active' : ''),
                title: disabled
                    ? '工作区已关闭技能工具，请先在「工作区」页启用'
                    : modeDescription(value),
                onclick: function () {
                    if (!disabled) {
                        switchMode(value);
                    }
                }
            };

            if (disabled) {
                attrs.disabled = true;
            }

            return el('button', attrs, [label]);
        }

        const skillsOff = state.workspace && state.workspace.skillToolsEnabled === false;
        const modeSwitch = el('div', { class: 'mode-switch' }, [
            modeButton('Standard', '标准'),
            modeButton('Plan', '计划'),
            modeButton('Ask', '问答'),
            modeButton('SkillAuthoring', '创建技能', skillsOff)
        ]);

        // ---- 待办清单 ----------------------------------------------------

        const todoPanel = renderTodoPanel(state);

        const enabledSkills = (state.skills || []).filter(function (s) { return s.enabled; }).length;
        const enabledTools = session.toolsEnabled || 0;
        const liveSpeed = state.liveUsage && state.liveUsage.tokensPerSecond;

        const info = el('span', {
            class: 'composer-hints',
            id: 'composerHints'
        }, [
            el('span', { id: 'composerHintsText', text: enabledSkills + ' 个技能 · ' + enabledTools + ' 个工具可用' }),
            liveSpeed ? el('span', { class: 'composer-speed', text: ' · ' + liveSpeed.toFixed(1) + ' tok/s' }) : null
        ]);

        return el('div', { class: 'chat-composer' }, [
            todoPanel,
            el('div', { class: 'composer-inner' }, [
                textarea,
                el('div', { class: 'composer-toolbar' }, [
                    el('div', { class: 'composer-left' }, [modeSwitch, info]),
                    el('div', { class: 'composer-actions' }, [usageButton, stopButton, sendButton])
                ])
            ])
        ]);
    }

    // ==================================================================
    // 工作模式
    // ==================================================================

    function modeDescription(mode) {
        switch (mode) {
            case 'Plan': return '先提问确认意图，再给出计划与待办清单，批准后才开始执行。';
            case 'Ask': return '只读问答：只读取工作区文件来回答，不写文件、不执行脚本。';
            case 'SkillAuthoring': return '创建技能：只使用技能工具，把工作步骤整理成可复用的技能包。';
            default: return '直接开工；只有目标含糊时才提问确认方向。';
        }
    }

    function switchMode(mode) {
        const H = window.Harness;

        if (live.active) {
            H.toast('生成中不能切换模式，请先停止或在下一轮切换', 'error');
            return;
        }

        H.call('session.mode', { mode: mode })
            .then(function (result) {
                if (result && result.stats) {
                    H.state.session = result.stats;
                }

                H.toast('已切换到「' + ((result && result.modeLabel) || mode) + '」模式', 'ok');
                H.render();
            })
            .catch(H.fail);
    }

    // ==================================================================
    // 待办清单面板
    // ==================================================================

    function renderTodoPanel(state) {
        const plan = state.plan || (state.session && state.session.plan) || null;
        const todos = (plan && plan.todos) || [];

        if (todos.length === 0) {
            return null;
        }

        const completed = plan.completed || 0;
        const total = plan.total || todos.length;
        const list = el('div', { class: 'todo-list' });

        todos.forEach(function (todo) {
            list.appendChild(el('div', {
                class: 'todo-item status-' + (todo.status || 'pending'),
                title: todo.note || ''
            }, [
                el('span', { class: 'todo-mark', text: todoMark(todo.status) }),
                el('span', { class: 'todo-title', text: todo.title || '' }),
                el('span', { class: 'todo-status', text: todoStatusLabel(todo.status) })
            ]));
        });

        return el('div', { class: 'todo-panel', id: 'todoPanel' }, [
            el('div', { class: 'todo-panel-head' }, [
                el('span', { class: 'todo-panel-title', text: '计划待办' }),
                el('span', { class: 'chip chip-outline', text: plan.status === 'approved' ? '已批准' : (plan.status === 'rejected' ? '待修改' : '草稿') }),
                el('span', { class: 'todo-progress', text: completed + ' / ' + total })
            ]),
            list
        ]);
    }

    function todoMark(status) {
        switch (status) {
            case 'completed': return '✓';
            case 'in_progress': return '▸';
            default: return '○';
        }
    }

    function todoStatusLabel(status) {
        switch (status) {
            case 'completed': return '完成';
            case 'in_progress': return '进行中';
            default: return '待办';
        }
    }

    /** 只重绘待办面板，避免整页重建把输入框里的草稿清掉。 */
    function refreshTodoPanel(state) {
        const host = document.querySelector('.chat-composer');

        if (!host) {
            return;
        }

        const existing = document.getElementById('todoPanel');
        const next = renderTodoPanel(state);

        if (existing) {
            existing.parentNode.removeChild(existing);
        }

        if (next) {
            host.insertBefore(next, host.firstChild);
        }
    }

    // ==================================================================
    // 用量抽屉
    // ==================================================================

    function openUsageDrawer(state) {
        if (live.drawer) {
            live.drawer.backdrop.remove();
            live.drawer.panel.remove();
            live.drawer = null;
        }

        const backdrop = el('div', { class: 'drawer-backdrop', onclick: closeUsageDrawer });
        const panel = el('div', { class: 'drawer usage-drawer' });
        const body = el('div', { class: 'drawer-body' });

        const refreshButton = el('button', {
            class: 'btn btn-sm btn-outline', title: '刷新用量明细',
            onclick: function () { loadUsage(state, body); }
        }, ['刷新']);

        const header = el('div', { class: 'drawer-header' }, [
            el('h2', { text: 'Token 用量' }),
            el('div', { class: 'drawer-actions' }, [
                refreshButton,
                el('button', { class: 'icon-button', title: '关闭', onclick: closeUsageDrawer }, [el('span', { text: '×' })])
            ])
        ]);

        panel.appendChild(header);
        panel.appendChild(body);
        document.body.appendChild(backdrop);
        document.body.appendChild(panel);

        live.drawer = { backdrop: backdrop, panel: panel };

        loadUsage(state, body);
    }

    function closeUsageDrawer() {
        if (!live.drawer) {
            return;
        }

        live.drawer.backdrop.remove();
        live.drawer.panel.remove();
        live.drawer = null;
    }

    function loadUsage(state, body) {
        window.Harness.call('session.usage', { max: 60 })
            .then(function (data) {
                D.clear(body);
                renderUsage(data || {}, state, body);
            })
            .catch(function (error) {
                D.clear(body);
                body.appendChild(el('p', { class: 'muted', text: '读取失败：' + error.message }));
            });
    }

    function renderUsage(data, state, body) {
        const usage = data.usage || {};
        const lastTurn = usage.lastTurn || {};
        const lastRound = usage.lastRound || {};
        const num = D.fmtNumber;

        body.appendChild(el('h3', { class: 'section-title', text: '累计（本会话）' }));
        body.appendChild(el('div', { class: 'stat-grid' }, [
            statCard('输入 tokens', num(usage.promptTokens), 'prompt_tokens 累计'),
            statCard('输出 tokens', num(usage.completionTokens), 'completion_tokens 累计'),
            statCard('缓存命中', num(usage.cacheHitTokens), usage.cacheSupported ? '命中 / (命中 + 未命中)' : '后端不支持'),
            statCard('缓存未命中', num(usage.cacheMissTokens), usage.cacheSupported ? '' : '后端不支持'),
            statCard('命中率', usage.cacheSupported ? Math.round((usage.cacheHitRate || 0) * 100) + '%' : '—', '整个会话累计'),
            statCard('上下文', num(usage.contextTokens) + ' / ' + num(usage.maxContextTokens), '估算的上下文占用')
        ]));

        body.appendChild(el('h3', { class: 'section-title', text: '上一轮' }));

        if (!lastTurn || !lastTurn.at) {
            body.appendChild(el('p', { class: 'muted', text: '还没有完成过一轮生成。' }));
        } else {
            body.appendChild(el('div', { class: 'stat-grid' }, [
                statCard('输出速度', (lastTurn.tokensPerSecond || 0).toFixed(1) + ' tok/s', '精确值：token / 流式时长'),
                statCard('首字延迟', D.fmtDuration(lastTurn.firstTokenMs || 0), '从请求发出到第一个片段'),
                statCard('流式时长', D.fmtDuration(lastTurn.streamMs || 0), '全部轮次的生成时间之和'),
                statCard('本轮耗时', D.fmtDuration(lastTurn.durationMs || 0), '含工具调用'),
                statCard('输入 / 输出', num(lastTurn.promptTokens) + ' / ' + num(lastTurn.completionTokens), (lastTurn.rounds || 0) + ' 轮请求'),
                statCard('本轮缓存', num(lastTurn.cacheHitTokens) + ' / ' + num(lastTurn.cacheMissTokens),
                    lastTurn.cacheSupported ? '命中 / 未命中' : '后端不支持')
            ]));

            if (lastRound && lastRound.at) {
                body.appendChild(el('p', { class: 'inline-hint' }, [
                    el('span', { text: '最近一次请求：' + num(lastRound.promptTokens) + ' 输入 / ' + num(lastRound.completionTokens) + ' 输出 · ' }),
                    el('span', { text: (lastRound.tokensPerSecond || 0).toFixed(1) + ' tok/s · 首字 ' + D.fmtDuration(lastRound.firstTokenMs || 0) })
                ]));
            }
        }

        const history = data.history || [];

        body.appendChild(el('h3', { class: 'section-title', text: '逐请求明细' }));

        if (history.length === 0) {
            body.appendChild(el('p', { class: 'muted', text: '还没有记录到任何请求。' }));
            return;
        }

        const head = el('thead', {}, [
            el('tr', {}, [
                el('th', { text: '时间' }),
                el('th', { text: '输入' }),
                el('th', { text: '输出' }),
                el('th', { text: '命中' }),
                el('th', { text: '未命中' }),
                el('th', { text: '命中率' })
            ])
        ]);

        const tbody = el('tbody', {});

        history.slice().reverse().forEach(function (record) {
            tbody.appendChild(el('tr', {}, [
                el('td', { class: 'mono', text: D.fmtTime(record.at) }),
                el('td', { class: 'num', text: num(record.promptTokens) }),
                el('td', { class: 'num', text: num(record.completionTokens) }),
                el('td', { class: 'num', text: num(record.cacheHitTokens) }),
                el('td', { class: 'num', text: num(record.cacheMissTokens) }),
                el('td', { class: 'num', text: record.cacheSupported ? Math.round((record.hitRate || 0) * 100) + '%' : '—' })
            ]));
        });

        body.appendChild(el('div', { class: 'table-wrap' }, [el('table', { class: 'grid' }, [head, tbody])]));
    }

    function statCard(label, value, hint) {
        return el('div', { class: 'stat-card' }, [
            el('div', { class: 'label', text: label }),
            el('div', { class: 'value', text: String(value === undefined || value === null ? '—' : value) }),
            hint ? el('div', { class: 'hint', text: hint }) : null
        ]);
    }

    // ==================================================================
    // 消息渲染
    // ==================================================================

    function renderMessages(state, column) {
        D.clear(column);

        const transcript = state.transcript || {};
        const messages = transcript.messages || [];
        const optimistic = state.optimisticUser || null;

        if (messages.length === 0 && !live.active && !optimistic) {
            column.appendChild(welcomeCard(state));
        }

        if ((transcript.offset || 0) > 0) {
            column.appendChild(el('div', {
                class: 'muted',
                style: { fontSize: '12px', textAlign: 'center' },
                text: '已省略更早的 ' + transcript.offset + ' 条消息（完整记录见工具调用历史与 .harness 日志）'
            }));
        }

        // 工具调用与它的结果在 transcript 里是两条消息（assistant.toolCalls + role=tool），
        // 这里按 toolCallId 把结果贴回对应的调用卡片；每一批工具调用收进一个折叠块。
        const callCards = new Map();
        const historyGroups = [];

        messages.forEach(function (message) {
            if (message && message.role === 'assistant' && (message.toolCalls || []).length > 0) {
                if (message.content) {
                    column.appendChild(renderAssistantMessage({
                        role: 'assistant',
                        content: message.content,
                        think: message.think,
                        turn: message.turn
                    }));
                }

                const batch = renderToolBatch(message.toolCalls, callCards);

                historyGroups.push(batch.details);
                column.appendChild(batch.node);

                return;
            }

            if (message && message.role === 'tool' && message.toolCallId && callCards.has(message.toolCallId)) {
                attachCallResult(callCards.get(message.toolCallId), message.content);

                return;
            }

            const node = renderMessage(message);

            if (node) {
                column.appendChild(node);
            }
        });

        // 所有结果都贴回之后再统计每批的状态，避免中途出现「全部待定」
        historyGroups.forEach(function (details) {
            refreshToolHistory(details);
        });

        // 乐观渲染：用户消息在 transcript 刷新回来之前就应当可见
        if (optimistic) {
            const last = messages.length > 0 ? messages[messages.length - 1] : null;

            if (!last || last.role !== 'user' || last.content !== optimistic) {
                column.appendChild(el('div', { class: 'msg msg-user' }, [
                    el('div', { class: 'msg-head' }, [el('span', { class: 'msg-role', text: '你' })]),
                    el('div', { class: 'msg-body' }, [el('div', { text: optimistic })])
                ]));
            }
        }

        if (live.active) {
            attachLiveNodes(column);
        }
    }

    function welcomeCard(state) {
        const skills = (state.skills || []).filter(function (s) { return s.enabled; });

        return el('div', { class: 'msg msg-assistant' }, [
            el('div', { class: 'msg-head' }, [el('span', { class: 'msg-role', text: 'HARNESS' })]),
            el('div', { class: 'msg-body' }, [
                el('p', { text: '这是一个只靠技能插件干活的工作台：它没有内置的文件、命令或联网工具。' }),
                el('p', {
                    class: 'muted',
                    text: skills.length > 0
                        ? '当前可用技能：' + skills.map(function (s) { return s.name; }).join('、')
                        : '当前还没有可用技能，请先在「技能」面板导入一个 SKILL 插件包。'
                }),
                el('p', { class: 'muted', text: '直接描述任务即可，模型会先 list_skills / load_skill，再按需读取技能文件与执行脚本。' })
            ])
        ]);
    }

    function renderMessage(message) {
        if (!message) {
            return null;
        }

        const role = message.role || 'assistant';

        if (role === 'system') {
            return el('details', { class: 'think' }, [
                el('summary', { text: '系统提示词 / system prompt' }),
                el('div', { class: 'think-body', text: message.content || '' })
            ]);
        }

        if (role === 'tool') {
            return renderToolResultCard(message);
        }

        if (role === 'assistant') {
            return renderAssistantMessage(message);
        }

        const attrs = { class: 'msg msg-user' };

        if (message.turn) {
            attrs.dataset = { turn: message.turn };
        }

        return el('div', attrs, [
            el('div', { class: 'msg-head' }, [el('span', { class: 'msg-role', text: '你' })]),
            el('div', { class: 'msg-body' }, [el('div', { text: message.content || '' })])
        ]);
    }

    function renderAssistantMessage(message) {
        const body = el('div', { class: 'msg-body' });

        // 重启后回放的思维链：默认折叠，点击展开
        if (message.think) {
            body.appendChild(el('details', { class: 'think' }, [
                el('summary', { text: '思考过程 · ' + message.think.length + ' 字' }),
                el('div', { class: 'think-body', text: message.think })
            ]));
        }

        if (message.content) {
            body.appendChild(el('div', {
                class: 'markdown', html: MD.render(message.content)
            }));
        }

        const calls = message.toolCalls || [];

        if (calls.length > 0 && !message.content) {
            body.appendChild(el('div', {
                class: 'muted',
                style: { fontSize: '12px' },
                text: '模型请求调用 ' + calls.length + ' 个工具…'
            }));
        }

        return el('div', { class: 'msg msg-assistant' }, [
            el('div', { class: 'msg-head' }, [
                el('span', { class: 'msg-role', text: 'HARNESS' })
            ]),
            body,
            message.content
                ? el('div', { class: 'msg-foot' }, [
                    el('button', {
                        class: 'btn btn-sm btn-outline msg-copy',
                        title: '复制这条回答的原始 Markdown 文本',
                        onclick: function () { copyAnswer(message.content); }
                    }, ['复制 Markdown'])
                ])
                : null
        ]);
    }

    /** 复制 assistant 的原始 Markdown（不是渲染后的 HTML）。 */
    function copyAnswer(markdown) {
        D.copyText(markdown || '').then(function (ok) {
            window.Harness.toast(ok ? '已复制 Markdown' : '复制失败：剪贴板不可用', ok ? 'ok' : 'error');
        });
    }

    function renderToolResultCard(message) {
        const details = el('details', { class: 'tool-card' });
        const content = String(message.content || '');
        const preview = D.truncate(D.firstLine(content), 120);

        details.appendChild(el('summary', {}, [
            el('span', { class: 'tool-name', text: '工具结果' }),
            el('span', { class: 'spacer' }),
            el('span', { class: 'tool-meta' }, [
                el('span', { text: content.length + ' 字符' })
            ]),
            el('span', { class: 'tool-meta', text: preview })
        ]));

        details.appendChild(el('div', { class: 'tool-card-body' }, [
            el('pre', { class: 'tool-result', text: content })
        ]));

        return el('div', { class: 'msg msg-tool' }, [details]);
    }

    /** 把 function call 的参数字符串解析成对象（解析失败时原样返回文本）。 */
    function parseArguments(text) {
        if (!text) {
            return {};
        }

        if (typeof text === 'object') {
            return text;
        }

        try {
            const value = JSON.parse(String(text));

            return value && typeof value === 'object' ? value : { value: String(text) };
        } catch (err) {
            return { value: String(text) };
        }
    }

    function classifyToolResult(content) {
        const text = String(content || '');

        if (!text) {
            return 'ok';
        }

        const lowered = text.toLowerCase();

        if (lowered.indexOf('permission denied') >= 0 ||
            lowered.indexOf('the user denied') >= 0 ||
            lowered.indexOf('security policy') >= 0) {
            return 'denied';
        }

        const head = text.trim();

        if (head.indexOf('{"success":false') === 0 ||
            head.indexOf('{"error"') === 0 ||
            /^error/i.test(head)) {
            return 'error';
        }

        return 'ok';
    }

    /**
     * 一批工具调用（一个 assistant.toolCalls 消息）折叠成一个 details。
     * 默认收起，summary 显示次数、工具名与完成情况。
     */
    function renderToolBatch(calls, callCards) {
        const cards = [];
        const names = [];
        const details = el('details', { class: 'tool-history' });
        const status = el('span', { class: 'tool-history-summary', text: '0 / ' + calls.length + ' 已返回' });

        calls.forEach(function (call) {
            const card = renderCallCard(call);

            if (call.id) {
                callCards.set(call.id, card);
            }

            cards.push(card);

            if (call.name && names.indexOf(call.name) < 0) {
                names.push(call.name);
            }
        });

        details.appendChild(el('summary', {}, [
            el('span', { class: 'tool-history-title', text: '工具调用 ' + calls.length + ' 次' }),
            el('span', { class: 'tool-history-names', text: names.slice(0, 8).join(', ') + (names.length > 8 ? ' …' : '') }),
            el('span', { class: 'spacer' }),
            status
        ]));

        details.appendChild(el('div', { class: 'tool-history-body' }, cards));

        return {
            details: details,
            node: el('div', { class: 'msg msg-tool msg-tool-batch' }, [details])
        };
    }

    /** 根据内部卡片的 status-* class 汇总一批工具调用的完成情况。 */
    function refreshToolHistory(details) {
        if (!details) {
            return;
        }

        const cards = details.querySelectorAll('.tool-card');
        const slot = details.querySelector('.tool-history-summary');
        let ok = 0;
        let denied = 0;
        let failed = 0;
        let pending = 0;

        Array.prototype.forEach.call(cards, function (card) {
            if (card.classList.contains('status-ok')) {
                ok += 1;
            } else if (card.classList.contains('status-denied')) {
                denied += 1;
            } else if (card.classList.contains('status-error') || card.classList.contains('status-failed')) {
                failed += 1;
            } else {
                pending += 1;
            }
        });

        if (!slot) {
            return;
        }

        if (pending === cards.length) {
            slot.textContent = '0 / ' + cards.length + ' 已返回';
            return;
        }

        const parts = [ok + ' / ' + cards.length + ' 成功'];

        if (denied > 0) {
            parts.push('拒绝 ' + denied);
        }
        if (failed > 0) {
            parts.push('失败 ' + failed);
        }
        if (pending > 0) {
            parts.push('进行中 ' + pending);
        }

        slot.textContent = parts.join(' · ');
    }

    /**
     * 由 transcript 里的 function call 还原一张工具卡片：
     * 参数直接展示，结果等 role=tool 的消息到达后由 attachCallResult 贴上来。
     */
    function renderCallCard(call) {
        const args = parseArguments(call.arguments);
        const keys = Object.keys(args);
        const details = el('details', { class: 'tool-card' });

        details.appendChild(el('summary', {}, [
            el('span', { class: 'tool-name', text: call.name || 'tool' }),
            el('span', { class: 'tool-meta', dataset: { role: 'status' } }, [
                el('span', { text: '调用中…' })
            ]),
            el('span', { class: 'spacer' }),
            el('span', { class: 'tool-meta' }, [
                el('span', {
                    text: keys.length > 0 ? keys.map(function (k) { return k + '=' + D.truncate(String(args[k]), 40); }).join('  ') : '无参数'
                })
            ])
        ]));

        const body = el('div', { class: 'tool-card-body' });

        if (keys.length > 0) {
            const grid = el('div', { class: 'tool-args' });

            keys.forEach(function (key) {
                grid.appendChild(el('span', { class: 'key', text: key }));
                grid.appendChild(el('span', { class: 'wrap', text: String(args[key]) }));
            });

            body.appendChild(grid);
        }

        details.appendChild(body);

        return el('div', { class: 'msg msg-tool' }, [details]);
    }

    /** 把工具结果贴到对应卡片上，并更新状态徽章。 */
    function attachCallResult(wrapper, content) {
        const details = wrapper.querySelector('.tool-card');
        const body = wrapper.querySelector('.tool-card-body');
        const statusSlot = wrapper.querySelector('[data-role="status"]');
        const status = classifyToolResult(content);
        const text = String(content || '');

        if (!details || !body) {
            return;
        }

        details.classList.add('status-' + status);

        if (statusSlot) {
            statusSlot.innerHTML = '';
            statusSlot.appendChild(el('span', { class: 'status-tag ' + status, text: statusLabel(status) }));
            statusSlot.appendChild(el('span', { text: text.length + ' 字符' }));
        }

        body.appendChild(el('pre', { class: 'tool-result', text: text }));

        refreshToolHistory(wrapper.closest('.tool-history'));
    }

    function renderToolEventCard(tool) {
        const status = tool.status || 'ok';
        const details = el('details', { class: 'tool-card status-' + status });
        const args = tool.arguments || {};
        const argKeys = Object.keys(args);

        details.appendChild(el('summary', {}, [
            el('span', { class: 'tool-name', text: tool.tool || 'tool' }),
            el('span', { class: 'status-tag ' + status, text: statusLabel(status) }),
            el('span', { class: 'spacer' }),
            el('span', { class: 'tool-meta' }, [
                el('span', { text: D.fmtDuration(tool.durationMs) }),
                el('span', { text: (tool.resultLength || 0) + ' 字符' })
            ])
        ]));

        const body = el('div', { class: 'tool-card-body' });

        if (argKeys.length > 0) {
            const grid = el('div', { class: 'tool-args' });

            argKeys.forEach(function (key) {
                grid.appendChild(el('span', { class: 'key', text: key }));
                grid.appendChild(el('span', { class: 'wrap', text: String(args[key]) }));
            });

            body.appendChild(grid);
        }

        if (tool.error) {
            body.appendChild(el('div', { class: 'chip chip-err', text: tool.error }));
        }

        if (tool.resultPreview) {
            body.appendChild(el('pre', { class: 'tool-result', text: tool.resultPreview }));
        }

        details.appendChild(body);

        return el('div', { class: 'msg msg-tool' }, [details]);
    }

    // ==================================================================
    // 流式输出
    // ==================================================================

    function attachLiveNodes(column) {
        let wrapper = column.querySelector('[data-live="1"]');

        if (!wrapper) {
            wrapper = el('div', { class: 'msg msg-assistant streaming', dataset: { live: '1' } });

            wrapper.appendChild(el('div', { class: 'msg-head' }, [
                el('span', { class: 'msg-role', text: 'HARNESS' }),
                el('span', { class: 'typing' }, [el('i'), el('i'), el('i')])
            ]));

            wrapper.appendChild(el('div', { class: 'msg-body' }));

            column.appendChild(wrapper);
        }

        live.nodes = {
            wrapper: wrapper,
            body: wrapper.querySelector('.msg-body')
        };

        paintLive();
    }

    function paintLive() {
        if (!live.nodes || !live.nodes.body) {
            return;
        }

        const body = live.nodes.body;
        body.innerHTML = '';

        if (live.think) {
            const details = el('details', { class: 'think', open: true }, [
                el('summary', { text: '思考过程' }),
                el('div', { class: 'think-body', text: live.think })
            ]);

            body.appendChild(details);
        }

        if (live.output) {
            body.appendChild(el('div', { class: 'markdown', html: MD.render(live.output) }));
        } else if (!live.think && live.tools.length === 0) {
            body.appendChild(el('div', { class: 'muted', text: '等待模型响应…' }));
        }

        if (live.tools.length > 0) {
            const cards = live.tools.map(renderToolEventCard);

            // 直播期间每帧都会重建 DOM，固定 open，避免用户的展开状态被下一帧冲掉
            body.appendChild(el('details', { class: 'tool-history', open: true }, [
                el('summary', {}, [
                    el('span', { class: 'tool-history-title', text: '工具调用 ' + live.tools.length + ' 次' }),
                    el('span', { class: 'spacer' }),
                    el('span', { class: 'tool-history-summary', text: '进行中…' })
                ]),
                el('div', { class: 'tool-history-body' }, cards)
            ]));
        }

        scrollToBottom(false);
    }

    function schedulePaint() {
        if (pendingRender) {
            return;
        }

        pendingRender = window.requestAnimationFrame(function () {
            pendingRender = null;
            paintLive();
        });
    }

    function scrollToBottom(force) {
        const stream = document.getElementById('chatStream');

        if (!stream) {
            return;
        }

        const distance = stream.scrollHeight - stream.scrollTop - stream.clientHeight;

        if (force || distance < 160) {
            stream.scrollTop = stream.scrollHeight;
        }
    }

    // ==================================================================
    // 操作
    // ==================================================================

    function callSend(text) {
        const H = window.Harness;

        H.state.optimisticUser = text;
        live.active = true;
        live.think = '';
        live.output = '';
        live.tools = [];

        H.render();

        H.call('session.send', { text: text }).catch(function (error) {
            live.active = false;
            H.toast(error.message, 'error');
            H.fail(error);
            H.render();
        });
    }

    function stop() {
        window.Harness.call('session.cancel', {}).catch(window.Harness.fail);
    }

    function createSession() {
        const H = window.Harness;

        H.call('session.create', {}).then(function (transcript) {
            invalidateToc();
            H.state.transcript = transcript;
            H.state.optimisticUser = null;
            return H.refresh();
        }).catch(H.fail);
    }

    function switchSession(id) {
        const H = window.Harness;

        if (live.active) {
            H.toast('当前会话还在生成，先停止再切换', 'error');
            return;
        }

        H.call('session.switch', { id: id }).then(function (transcript) {
            invalidateToc();
            H.state.transcript = transcript;
            H.state.optimisticUser = null;
            return H.refresh();
        }).catch(H.fail);
    }

    function renameSession(session) {
        const H = window.Harness;
        const title = D.prompt('新的会话标题', session.title || '');

        if (title === null || title === '') {
            return;
        }

        H.call('session.rename', { id: session.id, title: title })
            .then(function () { return H.refresh(); })
            .catch(H.fail);
    }

    function deleteSession(session) {
        const H = window.Harness;

        if (!D.confirm('删除会话「' + (session.title || session.id) + '」？\n记录会被移动到 .harness\\sessions\\.trash，可手动恢复。')) {
            return;
        }

        H.call('session.delete', { id: session.id })
            .then(function () {
                invalidateToc();
                return H.reloadTranscript().then(H.refresh);
            })
            .catch(H.fail);
    }

    function clearContext() {
        const H = window.Harness;

        if (!D.confirm('清空当前会话的上下文消息？\n这会让模型忘记之前的对话（日志与归档仍然保留）。')) {
            return;
        }

        H.call('session.clear', {})
            .then(function () { return H.reloadTranscript(); })
            .then(function () { return H.refresh(); })
            .catch(H.fail);
    }

    // ==================================================================
    // 事件
    // ==================================================================

    function handleEvent(name, payload, state) {
        if (name === 'llm.delta') {
            if (payload && payload.sessionId && state.session && payload.sessionId !== state.session.sessionId) {
                return true;
            }

            if (!live.active) {
                live.active = true;
                live.think = '';
                live.output = '';
                live.tools = [];
                window.Harness.render();
            }

            if (payload.kind === 'think') {
                live.think += payload.text || '';
            } else {
                live.output += payload.text || '';
            }

            schedulePaint();

            return true;
        }

        if (name === 'tool.call') {
            if (!live.active) {
                return true;
            }

            live.tools.push(payload || {});
            schedulePaint();

            return true;
        }

        if (name === 'plan.update' || name === 'todo.update') {
            state.plan = payload || null;

            if (state.session && payload) {
                state.session.plan = payload;
            }

            refreshTodoPanel(state);
            window.Harness.renderChrome();

            return true;
        }

        if (name === 'session.turns.changed') {
            if (payload && payload.sessionId && state.session && payload.sessionId !== state.session.sessionId) {
                return true;
            }

            loadToc(true);

            return true;
        }

        if (name === 'llm.state') {
            if (payload && payload.sessionId && state.session && payload.sessionId !== state.session.sessionId) {
                return true;
            }

            if (payload.mode === 'begin') {
                live.active = true;
                live.think = '';
                live.output = '';
                live.tools = [];

                window.Harness.render();

                return true;
            }

            live.active = false;
            live.think = '';
            live.output = '';
            live.tools = [];
            state.liveUsage = null;

            if (payload.stats) {
                state.session = payload.stats;
                state.usage = payload.stats.usage || state.usage;
                state.plan = payload.stats.plan || state.plan;
            }

            if (payload.error) {
                window.Harness.toast(payload.error, 'error');
            }

            window.Harness.reloadTranscript()
                .catch(function () {})
                .then(function () { return window.Harness.refresh(); });

            return true;
        }

        return false;
    }

    window.HarnessViews = window.HarnessViews || {};
    window.HarnessViews.chat = {
        renderSidebar: renderSidebar,
        renderEditor: renderEditor,
        handleEvent: handleEvent,
        isLive: function () { return live.active; },
        reset: function () {
            invalidateToc();
            closeUsageDrawer();
        },
        closeDrawer: closeUsageDrawer,
        resetLive: function () {
            live.active = false;
            live.think = '';
            live.output = '';
            live.tools = [];
            live.nodes = null;

            closeUsageDrawer();
        }
    };
})();
