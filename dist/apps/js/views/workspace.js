/* ==========================================================================
   workspace.js —— 工作区视图：选择/切换文件夹、沙盒档位、.harness 统计
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;

    const POLICIES = [
        {
            value: 'Readonly',
            label: '只读',
            desc: '工作区内允许读取；写入与脚本执行一律拒绝。适合只想让模型分析代码或数据的场景。'
        },
        {
            value: 'AskPermission',
            label: '询问',
            desc: '工作区内读取直接放行；写文件、执行技能脚本以及访问工作区之外的路径都会弹出确认框。默认档位。'
        },
        {
            value: 'FullControls',
            label: '完全控制',
            desc: '所有操作直接放行，不再打断你；每次调用仍然写入工具日志，便于事后审计。'
        }
    ];

    function policyOf(value) {
        return POLICIES.filter(function (p) { return p.value === value; })[0] || POLICIES[1];
    }

    // ==================================================================
    // 侧边栏
    // ==================================================================

    function renderSidebar(state, host) {
        D.clear(host);

        const workspace = state.workspace || {};

        host.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: '工作区 / Workspace' }),
            el('span', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button', title: '选择文件夹',
                    onclick: function () { window.Harness.chooseWorkspace(); }
                }, [el('span', { text: '＋' })])
            ])
        ]));

        const content = el('div', { class: 'sidebar-content' });

        if (workspace.path) {
            content.appendChild(el('div', { class: 'list-item active' }, [
                el('div', { class: 'list-item-title mono wrap', text: workspace.path }),
                el('div', { class: 'list-item-meta' }, [
                    el('span', { text: policyOf(workspace.security).label })
                ])
            ]));
        } else {
            content.appendChild(el('p', { class: 'sidebar-note', text: '尚未选择工作区。' }));
        }

        const recent = workspace.recent || [];

        if (recent.length > 0) {
            content.appendChild(el('div', {
                class: 'sidebar-header', style: { paddingTop: '12px' }
            }, [el('span', { text: '最近打开' })]));

            const list = el('div', { class: 'recent-list' });

            recent.forEach(function (path) {
                list.appendChild(el('div', {
                    class: 'recent-item',
                    title: path,
                    onclick: function () { openWorkspace(path); }
                }, [el('span', { class: 'mono', text: path })]));
            });

            content.appendChild(list);
        }

        host.appendChild(content);
    }

    // ==================================================================
    // 主编辑区
    // ==================================================================

    function renderEditor(state, host) {
        D.clear(host);

        const workspace = state.workspace || {};
        const harness = workspace.harness || {};

        const view = el('div', { class: 'editor-body' });

        view.appendChild(el('div', { class: 'view-header' }, [
            el('div', { class: 'view-title' }, [
                el('h1', { text: '工作区' }),
                el('span', {
                    class: 'sub',
                    text: workspace.path ? '沙盒边界与产物目录都以这个文件夹为根' : '选择或恢复一个文件夹开始'
                })
            ]),
            el('div', { class: 'view-actions' }, [
                el('button', {
                    class: 'btn btn-sm btn-outline', onclick: function () { window.Harness.chooseWorkspace(); }
                }, ['选择文件夹…']),
                el('button', {
                    class: 'btn btn-sm', onclick: function () { reveal('workspace'); }
                }, ['在资源管理器中打开'])
            ])
        ]));

        const scroll = el('div', { class: 'scroll-area' });

        // ── 当前工作区 ────────────────────────────────────────────
        const current = el('div', { class: 'section' }, [
            el('div', { class: 'section-title' }, [el('span', { text: '当前工作区' })])
        ]);

        if (!workspace.path) {
            current.appendChild(el('p', {
                class: 'muted',
                text: '还没有选择工作区。工作台会在所选文件夹里创建 .harness 目录，用来存放会话、工具调用日志与 LLM 请求日志。'
            }));
        } else {
            const dl = el('dl', { class: 'definition-list' }, [
                el('dt', { text: '路径' }),
                el('dd', { class: 'mono wrap', text: workspace.path }),
                el('dt', { text: '状态' }),
                el('dd', {}, [
                    el('span', {
                        class: 'chip ' + (workspace.exists ? 'chip-ok' : 'chip-err'),
                        text: workspace.exists ? '可访问' : '文件夹已不存在'
                    })
                ]),
                el('dt', { text: '产物目录' }),
                el('dd', { class: 'mono wrap', text: harness.root || '—' })
            ]);

            current.appendChild(dl);

            const actions = el('div', { class: 'form-actions' }, [
                el('button', { class: 'btn btn-sm btn-outline', onclick: function () { reveal('harness'); } }, ['打开 .harness']),
                el('button', { class: 'btn btn-sm btn-outline', onclick: function () { reveal('logs'); } }, ['工具日志']),
                el('button', { class: 'btn btn-sm btn-danger', onclick: closeWorkspace }, ['关闭工作区'])
            ]);

            current.appendChild(actions);
        }

        scroll.appendChild(current);

        // ── 沙盒策略 ──────────────────────────────────────────────
        const policySection = el('div', { class: 'section' }, [
            el('div', { class: 'section-title' }, [el('span', { text: '沙盒与安全权限' })])
        ]);

        const group = el('div', { class: 'policy-group' });

        POLICIES.forEach(function (policy) {
            group.appendChild(el('button', {
                class: 'policy-option' + (workspace.security === policy.value ? ' active' : ''),
                onclick: function () { switchPolicy(policy.value); }
            }, [policy.label]));
        });

        policySection.appendChild(group);
        policySection.appendChild(el('p', {
            class: 'policy-desc',
            text: policyOf(workspace.security).desc
        }));
        policySection.appendChild(el('p', {
            class: 'inline-hint',
            text: '技能包目录被视为工作台的只读插件区，读取技能文件不会弹窗；执行技能脚本始终受当前档位约束。'
        }));

        scroll.appendChild(policySection);

        // ── 技能工具总开关 ────────────────────────────────────────
        const skillSection = el('div', { class: 'section' }, [
            el('div', { class: 'section-title' }, [el('span', { text: '技能工具' })])
        ]);

        const skillEnabled = workspace.skillToolsEnabled !== false;
        const skillInput = el('input', { type: 'checkbox', id: 'skillToolsSwitch', checked: skillEnabled });
        const skillLabel = el('span', { text: skillEnabled ? '已启用技能工具' : '已禁用技能工具' });

        skillInput.addEventListener('change', function () {
            setSkillTools(skillInput.checked, skillLabel, skillInput);
        });

        skillSection.appendChild(el('label', {
            class: 'switch',
            title: '允许模型使用 list / load / read / execute / create 技能工具'
        }, [
            skillInput,
            el('span', { class: 'track' }),
            skillLabel
        ]));

        skillSection.appendChild(el('p', {
            class: 'inline-hint',
            text: '关闭后，模型在会话里看不到任何技能工具（包括 execute_skill_script 与 create_skill），即使 shell 被禁用也无法改用技能脚本；单个技能的启用/停用仍由「技能」页控制。'
        }));

        scroll.appendChild(skillSection);

        // ── 产物统计 ──────────────────────────────────────────────
        const stats = el('div', { class: 'section' }, [
            el('div', { class: 'section-title' }, [
                el('span', { text: '.harness 产物' }),
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    onclick: function () { window.Harness.refresh(); }
                }, ['刷新统计'])
            ])
        ]);

        stats.appendChild(el('div', { class: 'stat-grid' }, [
            statCard('会话', D.fmtNumber(harness.sessions || 0), '个'),
            statCard('工具运行', D.fmtNumber(harness.toolRuns || 0), '次 Sandbox 生命周期'),
            statCard('LLM 日志', D.fmtNumber(harness.llmRuns || 0), '次请求会话')
        ]));

        scroll.appendChild(stats);

        view.appendChild(scroll);
        host.appendChild(view);
    }

    function statCard(label, value, hint) {
        return el('div', { class: 'stat-card' }, [
            el('div', { class: 'label', text: label }),
            el('div', { class: 'value', text: value }),
            el('div', { class: 'hint', text: hint })
        ]);
    }

    // ==================================================================
    // 操作
    // ==================================================================

    function openWorkspace(path) {
        const H = window.Harness;

        H.call('workspace.open', { path: path })
            .then(function (snapshot) {
                H.applySnapshot(snapshot);
                H.state.transcript = null;
                H.state.optimisticUser = null;

                window.HarnessViews.chat.resetLive();

                return H.reloadTranscript();
            })
            .then(function () { return H.refresh(); })
            .catch(H.fail);
    }

    function closeWorkspace() {
        const H = window.Harness;

        if (!D.confirm('关闭当前工作区？会话记录仍会留在该文件夹的 .harness 目录中。')) {
            return;
        }

        H.call('workspace.close', {})
            .then(function (snapshot) {
                H.applySnapshot(snapshot);
                H.state.transcript = null;
                H.render();
            })
            .catch(H.fail);
    }

    function switchPolicy(policy) {
        const H = window.Harness;

        H.call('workspace.policy', { policy: policy })
            .then(function (result) {
                H.toast('沙盒档位已切换为「' + policyOf(result.policy).label + '」'
                    + (result.appliedImmediately ? '' : '（当前生成结束后生效）'), 'ok');

                return H.refresh();
            })
            .catch(H.fail);
    }

    function setSkillTools(enabled, label, input) {
        const H = window.Harness;

        H.call('workspace.skill-tools', { enabled: enabled })
            .then(function (result) {
                label.textContent = result.enabled ? '已启用技能工具' : '已禁用技能工具';
                H.toast(result.enabled
                    ? '已允许技能工具'
                    : '已关闭技能工具（含技能脚本与创建技能）', 'ok');

                return H.refresh();
            })
            .catch(function (error) {
                if (input) {
                    input.checked = !enabled;
                }

                label.textContent = !enabled ? '已启用技能工具' : '已禁用技能工具';
                H.fail(error);
            });
    }

    function reveal(target) {
        window.Harness.call('workspace.reveal', { target: target }).catch(window.Harness.fail);
    }

    window.HarnessViews = window.HarnessViews || {};
    window.HarnessViews.workspace = {
        renderSidebar: renderSidebar,
        renderEditor: renderEditor,
        handleEvent: function () { return false; },
        openWorkspace: openWorkspace
    };
})();
