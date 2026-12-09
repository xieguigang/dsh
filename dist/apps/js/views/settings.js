/* ==========================================================================
   settings.js —— LLM 配置：llm.ini 路径、provider / model / key（掩码）
   ========================================================================== */

(function () {
    'use strict';

    const D = window.HarnessDom;
    const el = D.el;

    /** Windows 资源管理器右键菜单的注册状态（异步加载，不进全局 state）。 */
    const integration = {
        data: null,
        loading: false
    };

    // ==================================================================
    // 侧边栏
    // ==================================================================

    function renderSidebar(state, host) {
        D.clear(host);

        const llm = state.llm || {};

        host.appendChild(el('div', { class: 'sidebar-header' }, [
            el('span', { text: '设置 / Settings' }),
            el('span', { class: 'actions' }, [
                el('button', {
                    class: 'icon-button', title: '重新读取 llm.ini',
                    onclick: function () { window.Harness.refresh(); }
                }, [el('span', { text: '⟳' })])
            ])
        ]));

        const content = el('div', { class: 'sidebar-content' });

        content.appendChild(el('div', { class: 'list-item' }, [
            el('div', { class: 'list-item-title', text: llm.model || '未配置模型' }),
            el('div', { class: 'list-item-meta' }, [
                el('span', { text: llm.provider || 'provider 未配置' })
            ]),
            el('div', { class: 'list-item-meta', style: { marginTop: '2px' } }, [
                el('span', { class: 'mono', text: llm.apiKey || '（未配置 key）' })
            ])
        ]));

        host.appendChild(content);

        host.appendChild(el('div', { class: 'sidebar-note' }, [
            el('div', { text: '当前生效文件' }),
            el('div', { class: 'mono wrap', text: llm.activeFile || '—' }),
            el('div', { style: { marginTop: '6px' }, text: llm.sharedExists ? '正在与 AthenaDesktop 共用同一份配置' : '使用工作台自己的配置副本' })
        ]));
    }

    // ==================================================================
    // 主编辑区
    // ==================================================================

    function renderEditor(state, host) {
        D.clear(host);

        const llm = state.llm || {};

        loadIntegration(false);

        const view = el('div', { class: 'editor-body' });

        view.appendChild(el('div', { class: 'view-header' }, [
            el('div', { class: 'view-title' }, [
                el('h1', { text: 'LLM 配置' }),
                el('span', { class: 'sub', text: '修改后立即重建运行时，新配置从下一条消息开始生效' })
            ]),
            el('div', { class: 'view-actions' }, [
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    onclick: function () { openIni(); }
                }, ['用记事本打开']),
                el('button', {
                    class: 'btn btn-sm btn-outline',
                    onclick: function () { window.Harness.refresh(); }
                }, ['重新读取'])
            ])
        ]));

        const scroll = el('div', { class: 'scroll-area' });
        const section = el('div', { class: 'section' });

        section.appendChild(el('div', { class: 'section-title' }, [
            el('span', { text: '模型端点' }),
            el('span', {
                class: 'chip ' + (llm.hasApiKey ? 'chip-ok' : 'chip-warn'),
                text: llm.hasApiKey ? '已配置密钥' : '缺少密钥'
            })
        ]));

        const form = el('div', { class: 'form-grid' });

        const provider = el('input', {
            type: 'text',
            id: 'cfgProvider',
            value: llm.provider || '',
            placeholder: 'openai://api.deepseek.com 或 ollama://127.0.0.1:11434'
        });

        const model = el('input', {
            type: 'text',
            id: 'cfgModel',
            value: llm.model || '',
            placeholder: 'deepseek-v4-flash'
        });

        const key = el('input', {
            type: 'password',
            id: 'cfgKey',
            value: '',
            placeholder: llm.hasApiKey ? '留空表示保持当前密钥（' + (llm.apiKey || '') + '）' : 'sk-…'
        });

        const showKey = el('button', {
            class: 'btn btn-sm btn-outline',
            onclick: function () {
                key.type = key.type === 'password' ? 'text' : 'password';
                showKey.textContent = key.type === 'password' ? '显示' : '隐藏';
            }
        }, ['显示']);

        const target = el('select', { id: 'cfgTarget' }, [
            el('option', { value: 'active' }, ['当前生效文件（' + shortPath(llm.activeFile) + '）']),
            el('option', { value: 'workbench' }, ['工作台默认配置（' + shortPath(llm.workbenchFile) + '）']),
            el('option', { value: 'shared' }, ['AthenaDesktop 共享配置（' + shortPath(llm.sharedFile) + '）'])
        ]);

        form.appendChild(el('label', { text: 'Provider' }));
        form.appendChild(provider);
        form.appendChild(el('label', { text: 'Model' }));
        form.appendChild(model);
        form.appendChild(el('label', { text: 'API Key' }));
        form.appendChild(el('div', { style: { display: 'flex', gap: '6px' } }, [key, showKey]));
        form.appendChild(el('label', { text: '保存到' }));
        form.appendChild(target);

        section.appendChild(form);

        section.appendChild(el('div', { class: 'form-actions' }, [
            el('button', {
                class: 'btn btn-primary',
                onclick: function () {
                    save(provider.value, model.value, key.value, target.value,
                         summaryProvider.value, summaryModel.value, summaryKey.value);
                }
            }, ['保存并重建运行时']),
            el('button', {
                class: 'btn btn-outline',
                onclick: function () {
                    provider.value = llm.provider || '';
                    model.value = llm.model || '';
                    key.value = '';
                    summaryProvider.value = llm.summaryProvider || '';
                    summaryModel.value = llm.summaryModel || '';
                    summaryKey.value = '';
                }
            }, ['撤销修改'])
        ]));

        section.appendChild(el('div', {
            class: 'inline-hint',
            style: { marginTop: '12px' },
            text: 'ini 结构为 [llm] 段下的 provider / model / key 三个键。provider 使用 openai://host 走 OpenAI 兼容接口，ollama://host:port 走本地 Ollama。'
        }));

        scroll.appendChild(section);

        // 摘要模型（可选）：会话标题 / 左侧目录标题
        const summarySection = el('div', { class: 'section' });

        summarySection.appendChild(el('div', { class: 'section-title' }, [
            el('span', { text: '摘要模型（可选）' }),
            el('span', {
                class: 'chip ' + (llm.hasSummaryModel ? 'chip-ok' : 'chip-outline'),
                text: llm.hasSummaryModel ? '已启用独立摘要模型' : '回退到主模型'
            })
        ]));

        const summaryProvider = el('input', {
            type: 'text',
            id: 'cfgSummaryProvider',
            value: llm.summaryProvider || '',
            placeholder: '留空表示与主模型相同（openai://… 或 ollama://…）'
        });

        const summaryModel = el('input', {
            type: 'text',
            id: 'cfgSummaryModel',
            value: llm.summaryModel || '',
            placeholder: '留空表示与主模型相同'
        });

        const summaryKey = el('input', {
            type: 'password',
            id: 'cfgSummaryKey',
            value: '',
            placeholder: llm.hasSummaryKey
                ? '留空保持当前摘要密钥（' + (llm.summaryApiKey || '') + '）'
                : '可留空，沿用主模型密钥'
        });

        const summaryForm = el('div', { class: 'form-grid' });

        summaryForm.appendChild(el('label', { text: 'Provider' }));
        summaryForm.appendChild(summaryProvider);
        summaryForm.appendChild(el('label', { text: 'Model' }));
        summaryForm.appendChild(summaryModel);
        summaryForm.appendChild(el('label', { text: 'API Key' }));
        summaryForm.appendChild(summaryKey);

        summarySection.appendChild(summaryForm);
        summarySection.appendChild(el('div', {
            class: 'inline-hint',
            style: { marginTop: '10px' },
            text: '用于生成会话标题与左侧目录里每一轮的标题。写入 llm.ini 的 [summary] 段；provider 与 model 都留空时回退到主模型，不会产生额外配置负担。'
        }));

        scroll.appendChild(summarySection);

        // Windows 资源管理器右键菜单
        const integrationInfo = integration.data || {};
        const integrationSection = el('div', { class: 'section', id: 'integrationSection' });
        let integrationChip = 'chip-outline';
        let integrationText = integration.loading ? '读取中…' : '未注册';

        if (integrationInfo.registered) {
            integrationChip = integrationInfo.current ? 'chip-ok' : 'chip-warn';
            integrationText = integrationInfo.current ? '已注册' : '需更新（指向旧路径）';
        }

        integrationSection.appendChild(el('div', { class: 'section-title' }, [
            el('span', { text: 'Windows 资源管理器右键菜单' }),
            el('span', { class: 'actions' }, [
                el('span', {
                    class: 'chip ' + integrationChip,
                    text: integrationText
                }),
                el('button', {
                    class: 'icon-button', title: '重新读取注册状态',
                    onclick: function () { loadIntegration(true); }
                }, [el('span', { text: '⟳' })])
            ])
        ]));

        integrationSection.appendChild(el('div', { class: 'integration-command mono wrap' }, [
            el('span', { text: integrationInfo.command || integrationInfo.expected || '—' })
        ]));

        integrationSection.appendChild(el('div', { class: 'form-actions' }, [
            el('button', {
                class: 'btn btn-primary',
                onclick: function () { registerExplorerMenu(); }
            }, ['注册右键菜单']),
            el('button', {
                class: 'btn btn-outline',
                onclick: function () { unregisterExplorerMenu(); }
            }, ['取消注册'])
        ]));

        integrationSection.appendChild(el('div', {
            class: 'inline-hint',
            style: { marginTop: '10px' },
            text: '注册到 HKCU\\Software\\Classes 下的 Directory\\shell（文件夹）、Directory\\Background（文件夹空白处）与 Drive（磁盘根目录）。只写当前用户，不需要管理员权限；点击菜单会启动一个新的 HarnessDev 进程，并以该文件夹作为工作区打开它最近的一条会话（没有会话时自动新建）。'
        }));

        scroll.appendChild(integrationSection);

        // 配置文件一览
        const files = el('div', { class: 'section' });
        files.appendChild(el('div', { class: 'section-title' }, [el('span', { text: '配置文件位置' })]));
        files.appendChild(el('dl', { class: 'definition-list' }, [
            el('dt', { text: '当前生效' }), el('dd', { class: 'mono wrap', text: llm.activeFile || '—' }),
            el('dt', { text: '工作台默认' }), el('dd', { class: 'mono wrap', text: llm.workbenchFile || '—' }),
            el('dt', { text: 'AthenaDesktop' }), el('dd', { class: 'mono wrap', text: llm.sharedFile || '—' }),
            el('dt', { text: '存在' }), el('dd', { text: llm.sharedExists ? 'AthenaDesktop 的配置存在，优先使用它' : '仅工作台自己的配置存在' })
        ]));

        scroll.appendChild(files);

        view.appendChild(scroll);
        host.appendChild(view);
    }

    function shortPath(path) {
        if (!path) {
            return '未确定';
        }

        const parts = String(path).split(/[\\/]/);

        return parts.length <= 2 ? path : '…\\' + parts.slice(-2).join('\\');
    }

    function loadIntegration(force) {
        if (integration.loading) {
            return;
        }

        if (integration.data && !force) {
            return;
        }

        integration.loading = true;

        window.Harness.call('integration.status')
            .then(function (data) {
                integration.data = data || {};
                integration.loading = false;

                if (window.Harness.state.view === 'settings') {
                    window.Harness.render();
                }
            })
            .catch(function (error) {
                integration.loading = false;
                window.Harness.fail(error);
            });
    }

    function registerExplorerMenu() {
        const H = window.Harness;

        H.call('integration.register', {})
            .then(function (status) {
                integration.data = status || {};
                H.toast('已注册资源管理器右键菜单', 'ok');
                H.render();
            })
            .catch(H.fail);
    }

    function unregisterExplorerMenu() {
        const H = window.Harness;

        H.call('integration.unregister', {})
            .then(function (status) {
                integration.data = status || {};
                H.toast('已移除资源管理器右键菜单', 'ok');
                H.render();
            })
            .catch(H.fail);
    }

    function save(provider, model, key, target, summaryProvider, summaryModel, summaryKey) {
        const H = window.Harness;

        H.call('settings.save', {
            provider: provider,
            model: model,
            key: key,
            target: target,
            summaryProvider: summaryProvider,
            summaryModel: summaryModel,
            summaryKey: summaryKey
        }).then(function (result) {
            H.toast('配置已保存到 ' + result.file, 'ok');
            H.state.llm = result.llm;

            return H.refresh();
        }).catch(H.fail);
    }

    function openIni() {
        window.Harness.call('settings.open', {})
            .then(function (result) {
                window.Harness.toast('已用记事本打开 ' + result.file, 'ok');
            })
            .catch(window.Harness.fail);
    }

    window.HarnessViews = window.HarnessViews || {};
    window.HarnessViews.settings = {
        renderSidebar: renderSidebar,
        renderEditor: renderEditor,
        handleEvent: function () { return false; }
    };
})();
