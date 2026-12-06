/* ==========================================================================
   app.js —— 启动引导、状态容器、视图路由、事件分发、权限弹窗、状态栏
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;
    const bridge = window.HarnessBridge;

    const dom = {
        sidebar: document.getElementById('sidebarBody'),
        editor: document.getElementById('editorBody'),
        workspacePathText: document.getElementById('workspacePathText'),
        sessionTitle: document.getElementById('sessionTitle'),
        modelBadge: document.getElementById('modelBadge'),
        statusConnection: document.getElementById('statusConnection'),
        statusConnectionText: document.getElementById('statusConnectionText'),
        statusModel: document.getElementById('statusModel'),
        statusPolicy: document.getElementById('statusPolicy'),
        statusWorkspace: document.getElementById('statusWorkspace'),
        statusBusy: document.getElementById('statusBusy'),
        statusTokens: document.getElementById('statusTokens'),
        statusCache: document.getElementById('statusCache'),
        activityDot: document.getElementById('activitySkillDot'),
        backdrop: document.getElementById('permissionBackdrop'),
        permOperation: document.getElementById('permissionOperation'),
        permTarget: document.getElementById('permissionTarget'),
        permScope: document.getElementById('permissionScope'),
        permJustification: document.getElementById('permissionJustification'),
        permCountdown: document.getElementById('permissionCountdown'),
        permSubtitle: document.getElementById('permissionSubtitle')
    };

    const state = {
        view: 'chat',
        app: {},
        workspace: { path: null, exists: false, security: 'AskPermission', recent: [], harness: {} },
        session: null,
        sessions: [],
        skills: [],
        llm: {},
        transcript: null,
        optimisticUser: null,
        permission: null,
        booted: false,
        initError: null
    };

    let permissionTimer = null;
    let toastHost = null;

    // ==================================================================
    // 工具函数
    // ==================================================================

    function policyLabel(policy) {
        switch (policy) {
            case 'Readonly': return '只读';
            case 'FullControls': return '完全控制';
            default: return '询问';
        }
    }

    function baseName(path) {
        if (!path) {
            return '';
        }

        const parts = String(path).split(/[\\/]/).filter(Boolean);

        return parts.length > 0 ? parts[parts.length - 1] : path;
    }

    function toast(message, kind) {
        if (!message) {
            return;
        }

        if (!toastHost) {
            toastHost = el('div', { class: 'toast-host' });
            document.body.appendChild(toastHost);
        }

        const node = el('div', { class: 'toast ' + (kind || '') }, [el('span', { text: String(message) })]);

        toastHost.appendChild(node);

        setTimeout(function () {
            if (node.parentNode) {
                node.parentNode.removeChild(node);
            }
        }, kind === 'error' ? 8000 : 4200);
    }

    function fail(error) {
        console.error('[harness]', error);
        toast(error && error.message ? error.message : String(error), 'error');
    }

    function call(command, payload) {
        return bridge.call(command, payload);
    }

    // ==================================================================
    // 快照与渲染
    // ==================================================================

    function applySnapshot(snapshot) {
        if (!snapshot) {
            return;
        }

        state.app = snapshot.app || {};
        state.workspace = snapshot.workspace || state.workspace;
        state.session = snapshot.session || null;
        state.sessions = snapshot.sessions || [];
        state.skills = snapshot.skills || [];
        state.llm = snapshot.llm || {};

        if (snapshot.pendingPermissions && snapshot.pendingPermissions.length > 0) {
            showPermission(snapshot.pendingPermissions[0]);
        }
    }

    function refresh() {
        return call('app.snapshot')
            .then(function (snapshot) {
                applySnapshot(snapshot);
                render();

                return snapshot;
            })
            .catch(function (error) {
                fail(error);
                throw error;
            });
    }

    function render() {
        renderChrome();

        const view = window.HarnessViews[state.view];

        if (!view) {
            return;
        }

        try {
            view.renderSidebar(state, dom.sidebar);
            view.renderEditor(state, dom.editor);
        } catch (error) {
            console.error('[harness] render failed', error);
            D.clear(dom.editor);
            dom.editor.appendChild(el('div', { class: 'empty-state' }, [
                el('h2', { text: '界面渲染出错' }),
                el('p', { class: 'muted', text: error.message })
            ]));
        }
    }

    function renderSidebar() {
        const view = window.HarnessViews[state.view];

        if (view) {
            view.renderSidebar(state, dom.sidebar);
        }
    }

    function renderChrome() {
        const workspace = state.workspace || {};
        const session = state.session || {};
        const llm = state.llm || {};

        dom.workspacePathText.textContent = workspace.path || '未打开工作区';
        dom.workspacePathText.title = workspace.path || '点击选择工作区';

        dom.sessionTitle.textContent = session.title || '—';

        const model = session.model || llm.model || 'no model';
        dom.modelBadge.textContent = model;
        dom.modelBadge.title = llm.provider || '';

        dom.statusModel.textContent = model;
        dom.statusPolicy.textContent = '沙盒：' + policyLabel(session.security || workspace.security);

        dom.statusWorkspace.textContent = workspace.path ? baseName(workspace.path) : '无工作区';
        dom.statusWorkspace.title = workspace.path || '';
        dom.statusWorkspace.classList.toggle('clickable', Boolean(workspace.path));

        const busy = Boolean(session.busy) ||
            (window.HarnessViews.chat && window.HarnessViews.chat.isLive());

        dom.statusBusy.hidden = !busy;

        const tokens = session.contextTokens || 0;
        dom.statusTokens.textContent = D.fmtNumber(tokens) + ' ctx · ' +
            D.fmtNumber(session.promptTokens || 0) + '↑ ' + D.fmtNumber(session.completionTokens || 0) + '↓';
        dom.statusTokens.title = '上下文估算 token / 累计输入 / 累计输出';

        if (session.cacheSupported && session.cacheHitRate > 0) {
            dom.statusCache.hidden = false;
            dom.statusCache.textContent = '缓存命中 ' + Math.round(session.cacheHitRate * 100) + '%';
        } else {
            dom.statusCache.hidden = true;
        }

        const enabledSkills = (state.skills || []).filter(function (skill) { return skill.enabled; }).length;
        dom.activityDot.textContent = String(enabledSkills);
        dom.activityDot.title = enabledSkills + ' 个技能已启用';

        const connection = dom.statusConnection;
        const dot = connection.querySelector('.status-dot');

        if (state.initError) {
            dot.className = 'status-dot err';
            dom.statusConnectionText.textContent = '宿主未连接';
        } else if (busy) {
            dot.className = 'status-dot busy';
            dom.statusConnectionText.textContent = '生成中';
        } else {
            dot.className = 'status-dot ok';
            dom.statusConnectionText.textContent = '已连接';
        }

        document.querySelectorAll('.activity').forEach(function (button) {
            button.classList.toggle('active', button.dataset.view === state.view);
        });
    }

    function switchView(name) {
        if (!window.HarnessViews[name] || state.view === name) {
            return;
        }

        state.view = name;

        // 视图可选的 reset()：进入视图前清掉一次性的筛选/选中状态
        const next = window.HarnessViews[name];

        if (next && next.reset) {
            next.reset();
        }

        render();
    }

    // ==================================================================
    // 会话记录
    // ==================================================================

    function reloadTranscript() {
        if (!state.workspace || !state.workspace.path) {
            state.transcript = null;
            state.optimisticUser = null;

            return Promise.resolve(null);
        }

        return call('session.transcript', { maxMessages: 400 })
            .then(function (transcript) {
                state.transcript = transcript;
                state.optimisticUser = null;

                if (transcript && transcript.stats) {
                    state.session = transcript.stats;
                }

                if (state.view === 'chat') {
                    render();
                } else {
                    renderChrome();
                }

                return transcript;
            })
            .catch(function (error) {
                fail(error);
                return null;
            });
    }

    // ==================================================================
    // 工作区
    // ==================================================================

    function chooseWorkspace() {
        call('workspace.browse', {})
            .then(function (picked) {
                if (!picked || picked.cancelled || !picked.path) {
                    return null;
                }

                return call('workspace.open', { path: picked.path }).then(function (snapshot) {
                    applySnapshot(snapshot);
                    state.transcript = null;
                    state.optimisticUser = null;

                    if (window.HarnessViews.chat.resetLive) {
                        window.HarnessViews.chat.resetLive();
                    }

                    return reloadTranscript();
                });
            })
            .then(function () { return refresh(); })
            .catch(fail);
    }

    // ==================================================================
    // 权限弹窗
    // ==================================================================

    function showPermission(permission) {
        // 没有 id 的请求无法回传决定，显示出来只会变成点不动的空弹窗
        if (!permission || !permission.id) {
            console.warn('[harness] ignore an empty permission request', permission);
            return;
        }

        state.permission = permission;

        dom.permOperation.textContent = permission.operation || '—';
        dom.permTarget.textContent = permission.target || '—';
        dom.permScope.textContent = permission.insideWorkspace ? '工作区内' : '工作区外';
        dom.permJustification.textContent = permission.justification || '（模型未提供理由）';
        dom.permSubtitle.textContent = permission.requestedPermission
            ? '模型请求一次性提权：' + permission.requestedPermission
            : '沙盒策略要求你确认这次操作';

        dom.backdrop.hidden = false;

        if (permissionTimer) {
            clearInterval(permissionTimer);
        }

        const expiresAt = permission.expiresAt ? new Date(permission.expiresAt).getTime() : 0;

        function tick() {
            if (!state.permission) {
                return;
            }

            const left = Math.max(0, Math.round((expiresAt - Date.now()) / 1000));

            dom.permCountdown.textContent = '剩余 ' + left + ' 秒，超时将按拒绝处理';

            if (left <= 0) {
                clearInterval(permissionTimer);
                permissionTimer = null;
            }
        }

        tick();
        permissionTimer = setInterval(tick, 1000);
    }

    function hidePermission() {
        state.permission = null;
        dom.backdrop.hidden = true;

        if (permissionTimer) {
            clearInterval(permissionTimer);
            permissionTimer = null;
        }
    }

    function resolvePermission(decision) {
        const permission = state.permission;

        if (!permission) {
            hidePermission();
            return;
        }

        hidePermission();

        call('permission.resolve', { id: permission.id, decision: decision })
            .then(function (result) {
                if (!result.applied) {
                    toast('这条授权请求已经失效（可能已超时）', 'error');
                } else if (decision === 'upgrade') {
                    toast('已允许本次操作，本轮结束后切换到「完全控制」', 'ok');
                }
            })
            .catch(fail);
    }

    // ==================================================================
    // 事件
    // ==================================================================

    function handleEvent(name, payload) {
        const view = window.HarnessViews[state.view];

        if (view && view.handleEvent && view.handleEvent(name, payload, state)) {
            renderChrome();
            return;
        }

        if (name === 'permission.request') {
            showPermission(payload);
            return;
        }

        if (name === 'permission.closed') {
            if (state.permission && (!payload.id || payload.id === state.permission.id)) {
                hidePermission();
            }
            return;
        }

        if (name === 'app.status') {
            refresh();

            if (payload && payload.reason === 'session.rebuild' && payload.buildError) {
                toast('运行时重建失败：' + payload.buildError, 'error');
            }

            return;
        }

        if (name === 'tool.call') {
            renderChrome();
        }
    }

    // ==================================================================
    // 启动
    // ==================================================================

    function boot() {
        D.clear(dom.sidebar);
        D.clear(dom.editor);

        dom.sidebar.appendChild(el('p', { class: 'sidebar-note', text: '正在连接宿主…' }));
        dom.editor.appendChild(el('div', { class: 'empty-state' }, [
            el('div', { class: 'pulse' }),
            el('p', { class: 'muted', text: '正在加载工作台状态…' })
        ]));

        call('app.init', {}, { timeoutMs: 30000 })
            .then(function (snapshot) {
                state.booted = true;
                applySnapshot(snapshot);
                render();

                return reloadTranscript();
            })
            .then(function () {
                render();
                focusInput();
            })
            .catch(function (error) {
                state.initError = error.message;

                D.clear(dom.sidebar);
                D.clear(dom.editor);

                dom.editor.appendChild(el('div', { class: 'empty-state' }, [
                    el('h2', { text: '无法初始化工作台' }),
                    el('p', { class: 'muted', text: error.message }),
                    el('button', {
                        class: 'btn btn-primary',
                        onclick: function () { boot(); }
                    }, ['重试'])
                ]));

                renderChrome();
            });
    }

    function focusInput() {
        const input = document.getElementById('chatInput');

        if (input) {
            input.focus();
        }
    }

    // ==================================================================
    // 交互绑定
    // ==================================================================

    document.getElementById('btnOpenWorkspace').addEventListener('click', chooseWorkspace);
    document.getElementById('workspacePath').addEventListener('click', chooseWorkspace);
    document.getElementById('btnSettings').addEventListener('click', function () { switchView('settings'); });

    document.querySelectorAll('.activity').forEach(function (button) {
        button.addEventListener('click', function () { switchView(button.dataset.view); });
    });

    dom.statusWorkspace.addEventListener('click', function () {
        if (state.workspace && state.workspace.path) {
            call('workspace.reveal', { target: 'workspace' }).catch(fail);
        }
    });

    document.getElementById('permissionDeny').addEventListener('click', function () { resolvePermission('deny'); });
    document.getElementById('permissionAllow').addEventListener('click', function () { resolvePermission('allow'); });
    document.getElementById('permissionUpgrade').addEventListener('click', function () { resolvePermission('upgrade'); });

    document.addEventListener('keydown', function (event) {
        if (event.ctrlKey && !event.shiftKey && !event.altKey) {
            const map = { '1': 'chat', '2': 'workspace', '3': 'skills', '4': 'logs', '5': 'settings', '6': 'files' };

            if (map[event.key]) {
                event.preventDefault();
                switchView(map[event.key]);
                return;
            }
        }

        if (event.key === 'Escape' && state.permission) {
            event.preventDefault();
            resolvePermission('deny');
            return;
        }

        if (event.key === 'Escape' && window.HarnessViews.chat && window.HarnessViews.chat.isLive()) {
            event.preventDefault();
            call('session.cancel', {}).catch(fail);
        }
    });

    // 侧边栏拖宽
    (function enableResize() {
        const resizer = document.getElementById('sidebarResizer');
        const sidebar = document.getElementById('sidebar');
        const workbench = document.querySelector('.workbench');

        if (!resizer || !sidebar) {
            return;
        }

        let dragging = false;

        resizer.addEventListener('mousedown', function (event) {
            dragging = true;
            event.preventDefault();
            document.body.style.cursor = 'col-resize';
        });

        window.addEventListener('mousemove', function (event) {
            if (!dragging) {
                return;
            }

            const width = Math.min(Math.max(220, event.clientX - 48), 560);

            workbench.style.gridTemplateColumns = 'var(--activity-width) ' + width + 'px minmax(0, 1fr)';
        });

        window.addEventListener('mouseup', function () {
            if (dragging) {
                dragging = false;
                document.body.style.cursor = '';
            }
        });
    })();

    // 前端异常也写进宿主的日志：白屏最难查，至少留下一条线索
    window.addEventListener('error', function (event) {
        call('app.log', {
            level: 'error',
            message: (event.message || 'script error') + ' @ ' + (event.filename || '') + ':' + (event.lineno || 0)
        }).catch(function () {});
    });

    window.addEventListener('unhandledrejection', function (event) {
        const reason = event.reason && event.reason.message ? event.reason.message : String(event.reason);

        call('app.log', { level: 'reject', message: reason }).catch(function () {});
    });

    bridge.on('llm.delta', function (payload) { handleEvent('llm.delta', payload); });
    bridge.on('llm.state', function (payload) { handleEvent('llm.state', payload); });
    bridge.on('tool.call', function (payload) { handleEvent('tool.call', payload); });
    bridge.on('permission.request', function (payload) { handleEvent('permission.request', payload); });
    bridge.on('permission.closed', function (payload) { handleEvent('permission.closed', payload); });
    bridge.on('app.status', function (payload) { handleEvent('app.status', payload); });
    bridge.on('workspace.changed', function (payload) { handleEvent('workspace.changed', payload); });

    // 页面可见时轻量校准一次状态（例如宿主在后台写入了新的日志）
    document.addEventListener('visibilitychange', function () {
        if (document.visibilityState === 'visible' && state.booted) {
            call('app.snapshot').then(function (snapshot) {
                state.session = snapshot.session || state.session;
                state.sessions = snapshot.sessions || state.sessions;
                renderChrome();
            }).catch(function () {});
        }
    });

    window.Harness = {
        state: state,
        call: call,
        fail: fail,
        toast: toast,
        render: render,
        renderSidebar: renderSidebar,
        refresh: refresh,
        applySnapshot: applySnapshot,
        reloadTranscript: reloadTranscript,
        chooseWorkspace: chooseWorkspace,
        switchView: switchView
    };

    window.harnessFocusInput = focusInput;

    boot();
})();
