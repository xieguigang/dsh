/* ==========================================================================
   app.js —— 启动引导、状态容器、视图路由、事件分发、权限弹窗、状态栏
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;
    const MD = window.HarnessMarkdown;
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
        statusMode: document.getElementById('statusMode'),
        statusPolicy: document.getElementById('statusPolicy'),
        statusWorkspace: document.getElementById('statusWorkspace'),
        statusBusy: document.getElementById('statusBusy'),
        statusSpeed: document.getElementById('statusSpeed'),
        statusTokens: document.getElementById('statusTokens'),
        statusCache: document.getElementById('statusCache'),
        activityDot: document.getElementById('activitySkillDot'),
        backdrop: document.getElementById('permissionBackdrop'),
        permOperation: document.getElementById('permissionOperation'),
        permTarget: document.getElementById('permissionTarget'),
        permScope: document.getElementById('permissionScope'),
        permJustification: document.getElementById('permissionJustification'),
        permCountdown: document.getElementById('permissionCountdown'),
        permSubtitle: document.getElementById('permissionSubtitle'),
        questionBackdrop: document.getElementById('questionBackdrop'),
        questionSubtitle: document.getElementById('questionSubtitle'),
        questionBody: document.getElementById('questionBody'),
        questionDecline: document.getElementById('questionDecline'),
        questionSubmit: document.getElementById('questionSubmit'),
        planBackdrop: document.getElementById('planBackdrop'),
        planTitle: document.getElementById('planTitle'),
        planSubtitle: document.getElementById('planSubtitle'),
        planPreview: document.getElementById('planPreview'),
        planTodoPreview: document.getElementById('planTodoPreview'),
        planFeedback: document.getElementById('planFeedback'),
        planApprove: document.getElementById('planApprove'),
        planReject: document.getElementById('planReject')
    };

    const state = {
        view: 'chat',
        app: {},
        workspace: { path: null, exists: false, security: 'AskPermission', recent: [], harness: {} },
        session: null,
        sessions: [],
        skills: [],
        tools: [],
        llm: {},
        transcript: null,
        plan: null,
        usage: null,
        liveUsage: null,
        optimisticUser: null,
        permission: null,
        question: null,
        planRequest: null,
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

    function modeLabel(mode) {
        switch (mode) {
            case 'Plan': return '计划';
            case 'Ask': return '问答';
            default: return '标准';
        }
    }

    function modeDescription(mode) {
        switch (mode) {
            case 'Plan': return '先提问确认意图，再给出计划与待办清单，批准后才开始执行。';
            case 'Ask': return '只读问答：只读取工作区文件来回答，不写文件、不执行脚本。';
            default: return '直接开工；只有目标含糊时才提问确认方向。';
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
        state.tools = snapshot.tools || state.tools || [];
        state.llm = snapshot.llm || {};

        if (state.session) {
            state.plan = state.session.plan || null;
            state.usage = state.session.usage || state.usage;
        }

        if (snapshot.pendingPermissions && snapshot.pendingPermissions.length > 0) {
            showPermission(snapshot.pendingPermissions[0]);
        }

        loadPendingQuestion();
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
        dom.statusMode.textContent = '模式：' + (session.modeLabel || modeLabel(session.mode));
        dom.statusMode.title = modeDescription(session.mode);
        dom.statusPolicy.textContent = '沙盒：' + policyLabel(session.effectiveSecurity || session.security || workspace.security);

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

        const usage = state.usage || session.usage || {};
        const lastTurn = usage.lastTurn || {};
        const live = state.liveUsage;

        if (session.cacheSupported && session.cacheHitRate > 0) {
            dom.statusCache.hidden = false;
            dom.statusCache.textContent = '缓存命中 ' + Math.round(session.cacheHitRate * 100) + '%';
            dom.statusCache.title = '命中 ' + D.fmtNumber(usage.cacheHitTokens || 0) +
                ' / 未命中 ' + D.fmtNumber(usage.cacheMissTokens || 0);
        } else {
            dom.statusCache.hidden = true;
        }

        const speed = live && live.tokensPerSecond ? live.tokensPerSecond : (lastTurn.tokensPerSecond || 0);

        if (speed > 0) {
            dom.statusSpeed.hidden = false;
            dom.statusSpeed.textContent = speed.toFixed(1) + ' tok/s' + (live ? '（估算）' : '');
            dom.statusSpeed.title = live
                ? '生成中的估算速度，回合结束后换成精确值'
                : '上一轮的输出速度：' + D.fmtNumber(lastTurn.completionTokens || 0) + ' tokens / ' +
                  D.fmtDuration(lastTurn.streamMs || 0) + ' 流式时长';
        } else {
            dom.statusSpeed.hidden = true;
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

        // 离开当前视图前，让它关掉自己开着的浮层（例如会话视图的用量抽屉）
        const current = window.HarnessViews[state.view];

        if (current && current.closeDrawer) {
            current.closeDrawer();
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
    // 模型提问 / 计划确认
    // ==================================================================

    function showQuestion(payload) {
        if (!payload || !payload.id || !payload.questions) {
            return;
        }

        state.question = payload;

        const count = payload.questions.length;

        dom.questionSubtitle.textContent = count + ' 个问题 · 回答后模型会继续根据这些答案工作';
        D.clear(dom.questionBody);

        payload.questions.forEach(function (question) {
            dom.questionBody.appendChild(renderQuestion(question));
        });

        dom.questionBackdrop.hidden = false;

        const firstInput = dom.questionBody.querySelector('input, textarea');

        if (firstInput) {
            firstInput.focus();
        }
    }

    function renderQuestion(question) {
        const box = el('div', { class: 'question-item', dataset: { questionId: question.id || '' } });

        box.appendChild(el('div', { class: 'question-head' }, [
            question.header ? el('span', { class: 'chip chip-outline', text: question.header }) : null,
            el('span', { class: 'question-text', text: question.question || '' })
        ]));

        const options = question.options || [];

        if (options.length > 0) {
            const list = el('div', { class: 'question-options' });

            options.forEach(function (choice, index) {
                const input = el('input', {
                    type: question.multiSelect ? 'checkbox' : 'radio',
                    name: 'q_' + (question.id || index),
                    value: choice.label || ('选项 ' + (index + 1))
                });

                if (!question.multiSelect && index === 0) {
                    input.checked = true;
                }

                list.appendChild(el('label', { class: 'question-option' }, [
                    input,
                    el('span', { class: 'question-option-main' }, [
                        el('span', { class: 'question-option-label', text: choice.label || '' }),
                        choice.description ? el('span', { class: 'question-option-desc', text: choice.description }) : null
                    ])
                ]));
            });

            box.appendChild(list);
        } else {
            box.appendChild(el('textarea', {
                class: 'question-input',
                rows: '2',
                placeholder: '输入你的回答…'
            }));
        }

        return box;
    }

    function collectAnswers() {
        const answers = {};

        Array.prototype.forEach.call(dom.questionBody.querySelectorAll('.question-item'), function (item) {
            const id = item.dataset.questionId;

            if (!id) {
                return;
            }

            const checked = item.querySelectorAll('input:checked');

            if (checked.length > 0) {
                answers[id] = Array.prototype.map.call(checked, function (input) {
                    return input.value;
                }).join(', ');

                return;
            }

            const textarea = item.querySelector('textarea');

            if (textarea) {
                answers[id] = textarea.value.trim();
            }
        });

        return answers;
    }

    function submitQuestion() {
        const question = state.question;

        if (!question) {
            hideQuestion();
            return;
        }

        const answers = collectAnswers();

        hideQuestion();

        call('question.resolve', { id: question.id, answers: answers })
            .then(function (result) {
                if (!result.applied) {
                    toast('这条提问已经失效（可能已超时）', 'error');
                }
            })
            .catch(fail);
    }

    function declineQuestion() {
        const question = state.question;

        hideQuestion();

        if (!question) {
            return;
        }

        // 空答案集合在宿主侧按「取消提问」处理，模型会收到 declined 结果
        call('question.resolve', { id: question.id, answers: {} }).catch(function () {});
    }

    function hideQuestion() {
        state.question = null;
        dom.questionBackdrop.hidden = true;
    }

    function showPlan(payload) {
        if (!payload || !payload.id) {
            return;
        }

        state.planRequest = payload;
        dom.planPreview.innerHTML = MD.render(payload.plan || '');
        D.clear(dom.planTodoPreview);

        (payload.todos || []).forEach(function (todo) {
            dom.planTodoPreview.appendChild(el('div', {
                class: 'todo-item status-' + (todo.status || 'pending')
            }, [
                el('span', { class: 'todo-mark', text: todoMark(todo.status) }),
                el('span', { class: 'todo-title', text: todo.title || '' })
            ]));
        });

        dom.planFeedback.value = '';
        dom.planBackdrop.hidden = false;
    }

    function hidePlan() {
        state.planRequest = null;
        dom.planBackdrop.hidden = true;
    }

    function resolvePlan(approved) {
        const request = state.planRequest;
        const feedback = dom.planFeedback.value.trim();

        hidePlan();

        if (!request) {
            return;
        }

        call('plan.resolve', {
            id: request.id,
            decision: approved ? 'approve' : 'reject',
            feedback: feedback
        })
            .then(function (result) {
                if (!result.applied) {
                    toast('这条计划请求已经失效（可能已超时）', 'error');
                } else if (approved) {
                    toast('已批准计划，模型开始执行', 'ok');
                }
            })
            .catch(fail);
    }

    function todoMark(status) {
        switch (status) {
            case 'completed': return '✓';
            case 'in_progress': return '▸';
            default: return '○';
        }
    }

    /** 页面刷新后重新捡起未决的提问 / 计划请求。 */
    function loadPendingQuestion() {
        if (!state.question) {
            call('question.pending').then(function (result) {
                const items = (result && result.pending) || [];

                if (items.length > 0 && !state.question) {
                    showQuestion(items[0]);
                }
            }).catch(function () {});
        }

        if (!state.planRequest) {
            call('plan.pending').then(function (result) {
                const items = (result && result.pending) || [];

                if (items.length > 0 && !state.planRequest) {
                    showPlan(items[0]);
                }
            }).catch(function () {});
        }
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

        if (name === 'question.request') {
            showQuestion(payload);
            return;
        }

        if (name === 'question.closed') {
            if (state.question && (!payload.id || payload.id === state.question.id)) {
                hideQuestion();
            }
            return;
        }

        if (name === 'plan.request') {
            showPlan(payload);
            return;
        }

        if (name === 'plan.closed') {
            if (state.planRequest && (!payload.id || payload.id === state.planRequest.id)) {
                hidePlan();
            }
            return;
        }

        if (name === 'session.title') {
            if (payload && payload.title) {
                if (state.session && (!payload.sessionId || payload.sessionId === state.session.sessionId)) {
                    state.session.title = payload.title;
                }

                (state.sessions || []).forEach(function (session) {
                    if (session.id === payload.sessionId) {
                        session.title = payload.title;
                    }
                });

                dom.sessionTitle.textContent = (state.session && state.session.title) || '—';
                renderChrome();

                if (state.view === 'chat') {
                    renderSidebar();
                }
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

        if (name === 'llm.usage') {
            if (payload && payload.live) {
                state.liveUsage = payload;
            } else {
                state.liveUsage = null;

                if (payload) {
                    state.usage = Object.assign({}, state.usage || {}, { lastTurn: payload });
                }
            }

            updateSpeedHint();
            renderChrome();

            return;
        }

        if (name === 'plan.update' || name === 'todo.update') {
            state.plan = payload || null;

            if (state.session && payload) {
                state.session.plan = payload;
            }

            return;
        }

        if (name === 'tool.call') {
            renderChrome();
        }
    }

    /** 输入区右侧的实时 tok/s（不重建 DOM，避免打断输入）。 */
    function updateSpeedHint() {
        const hints = document.getElementById('composerHints');

        if (!hints) {
            return;
        }

        const live = state.liveUsage;
        const speed = live && live.tokensPerSecond ? live.tokensPerSecond : 0;
        const skills = (state.skills || []).filter(function (skill) { return skill.enabled; }).length;
        const tools = (state.session && state.session.toolsEnabled) || 0;
        const base = skills + ' 个技能 · ' + tools + ' 个工具可用';

        hints.textContent = base + (speed > 0 ? ' · ' + speed.toFixed(1) + ' tok/s' : '');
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

    dom.questionSubmit.addEventListener('click', submitQuestion);
    dom.questionDecline.addEventListener('click', declineQuestion);
    dom.planApprove.addEventListener('click', function () { resolvePlan(true); });
    dom.planReject.addEventListener('click', function () { resolvePlan(false); });

    document.addEventListener('keydown', function (event) {
        if (event.ctrlKey && !event.shiftKey && !event.altKey) {
            const map = { '1': 'chat', '2': 'workspace', '3': 'skills', '4': 'logs', '5': 'settings', '6': 'files', '7': 'tools' };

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
    bridge.on('llm.usage', function (payload) { handleEvent('llm.usage', payload); });
    bridge.on('question.request', function (payload) { handleEvent('question.request', payload); });
    bridge.on('question.closed', function (payload) { handleEvent('question.closed', payload); });
    bridge.on('plan.request', function (payload) { handleEvent('plan.request', payload); });
    bridge.on('plan.closed', function (payload) { handleEvent('plan.closed', payload); });
    bridge.on('plan.update', function (payload) { handleEvent('plan.update', payload); });
    bridge.on('todo.update', function (payload) { handleEvent('todo.update', payload); });
    bridge.on('session.title', function (payload) { handleEvent('session.title', payload); });
    bridge.on('session.turns.changed', function (payload) { handleEvent('session.turns.changed', payload); });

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
        renderChrome: renderChrome,
        renderSidebar: renderSidebar,
        refresh: refresh,
        applySnapshot: applySnapshot,
        reloadTranscript: reloadTranscript,
        chooseWorkspace: chooseWorkspace,
        switchView: switchView,
        modeLabel: modeLabel,
        modeDescription: modeDescription
    };

    window.harnessFocusInput = focusInput;

    boot();
})();
