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

        const agent = state.agent || {};

        content.appendChild(el('div', { class: 'list-item', style: { marginTop: '4px' } }, [
            el('div', { class: 'list-item-title', text: '运行参数' }),
            el('div', { class: 'list-item-meta' }, [
                el('span', { text: '温度 ' + (agent.temperature !== undefined ? agent.temperature : '—') }),
                el('span', { text: '· 轮次 ' + (agent.maxRounds !== undefined ? agent.maxRounds : '—') }),
                el('span', { text: '· 上下文 ' + (agent.maxContextTokens !== undefined ? D.fmtNumber(agent.maxContextTokens) : '—') })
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

        // 运行参数：温度 / 最大轮次 / 上下文预算（工作区级，保存在 .harness\agent.json）
        const runtime = state.agent || {};
        const defaults = runtime.defaults || { temperature: 0.2, maxRounds: 40, maxContextTokens: 128000 };
        const limits = runtime.limits || {};
        const temperatureLimit = limits.temperature || {};
        const roundsLimit = limits.maxRounds || {};
        const contextLimit = limits.maxContextTokens || {};

        const runtimeSection = el('div', { class: 'section' });

        runtimeSection.appendChild(el('div', { class: 'section-title' }, [
            el('span', { text: '运行参数' }),
            el('span', {
                class: 'chip chip-outline',
                text: runtime.file ? '工作区设置' : '默认值'
            })
        ]));

        const temperature = el('input', {
            type: 'number', id: 'cfgTemperature', min: String(temperatureLimit.min !== undefined ? temperatureLimit.min : 0),
            max: String(temperatureLimit.max !== undefined ? temperatureLimit.max : 2), step: '0.1',
            value: String(runtime.temperature !== undefined ? runtime.temperature : defaults.temperature)
        });

        const maxRounds = el('input', {
            type: 'number', id: 'cfgMaxRounds', min: String(roundsLimit.min !== undefined ? roundsLimit.min : 1),
            max: String(roundsLimit.max !== undefined ? roundsLimit.max : 500), step: '1',
            value: String(runtime.maxRounds !== undefined ? runtime.maxRounds : defaults.maxRounds)
        });

        const maxContext = el('input', {
            type: 'number', id: 'cfgMaxContext', min: String(contextLimit.min !== undefined ? contextLimit.min : 4096),
            max: String(contextLimit.max !== undefined ? contextLimit.max : 2000000), step: '1024',
            value: String(runtime.maxContextTokens !== undefined ? runtime.maxContextTokens : defaults.maxContextTokens)
        });

        const runtimeForm = el('div', { class: 'form-grid' });

        runtimeForm.appendChild(el('label', { text: '温度' }));
        runtimeForm.appendChild(el('div', { class: 'field-row' }, [
            temperature,
            el('span', { class: 'inline-hint', text: '0 更确定，2 更发散；默认 ' + defaults.temperature })
        ]));

        runtimeForm.appendChild(el('label', { text: '最大轮次' }));
        runtimeForm.appendChild(el('div', { class: 'field-row' }, [
            maxRounds,
            el('span', {
                class: 'inline-hint',
                text: '一次生成最多允许的工具调用轮数；默认 ' + defaults.maxRounds + '，复杂任务可调到 80–200'
            })
        ]));

        runtimeForm.appendChild(el('label', { text: '上下文预算' }));
        runtimeForm.appendChild(el('div', { class: 'field-row' }, [
            maxContext,
            el('span', { class: 'inline-hint', text: 'token 数；默认 ' + D.fmtNumber(defaults.maxContextTokens) })
        ]));

        runtimeSection.appendChild(runtimeForm);

        runtimeSection.appendChild(el('div', { class: 'form-actions' }, [
            el('button', {
                class: 'btn btn-primary',
                onclick: function () {
                    saveRuntime(temperature.value, maxRounds.value, maxContext.value);
                }
            }, ['保存运行参数并重建运行时']),
            el('button', {
                class: 'btn btn-outline',
                onclick: function () {
                    temperature.value = defaults.temperature;
                    maxRounds.value = defaults.maxRounds;
                    maxContext.value = defaults.maxContextTokens;
                }
            }, ['填入默认值'])
        ]));

        runtimeSection.appendChild(el('div', {
            class: 'inline-hint',
            style: { marginTop: '10px' },
            text: '轮次用尽时这一轮会以「工具轮次用完」结束；提高上限可以让复杂任务继续。参数保存在当前工作区的 .harness\\agent.json，' +
                '保存后立即重建运行时，从下一轮请求开始生效。'
        }));

        if (runtime.file) {
            runtimeSection.appendChild(el('p', { class: 'inline-hint mono wrap', text: runtime.file }));
        }

        scroll.appendChild(runtimeSection);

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

    function saveRuntime(temperature, maxRounds, maxContextTokens) {
        const H = window.Harness;

        H.call('agent.settings.save', {
            temperature: temperature,
            maxRounds: maxRounds,
            maxContextTokens: maxContextTokens
        }).then(function (result) {
            H.state.agent = result.agent;
            H.toast('运行参数已保存：温度 ' + result.agent.temperature +
                '，最大轮次 ' + result.agent.maxRounds +
                '，上下文 ' + D.fmtNumber(result.agent.maxContextTokens), 'ok');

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
