(() => {
    'use strict';

    const $ = (id) => document.getElementById(id);
    const $$ = (selector, root = document) => Array.from(root.querySelectorAll(selector));

    const PAGE_META = {
        home: { title: '主页', label: '主页' },
        disks: { title: '磁盘管理', label: '磁盘管理' },
        tools: { title: '运维工具', label: '运维工具' }
    };

    const state = {
        page: 'home',
        overview: null,
        tools: [],
        disks: null,
        configVersion: -1,
        toolsVersion: -1,
        activeTool: null,
        mountDevice: null,
        gpuPanels: new Map(),
        gpuSequence: 0,
        overviewInFlight: false,
        diskInFlight: false,
        online: false,
        wasOnline: false,
        diskTimer: null,
        overviewTimer: null,
        configFlashTimer: null
    };

    /* ------------------------------------------------------------ utilities */

    function escapeHtml(value) {
        return String(value ?? '')
            .replaceAll('&', '&amp;')
            .replaceAll('<', '&lt;')
            .replaceAll('>', '&gt;')
            .replaceAll('"', '&quot;')
            .replaceAll("'", '&#39;');
    }

    function clamp(value, min, max) {
        return Math.min(max, Math.max(min, value));
    }

    function formatBytes(bytes, digits = 1) {
        const value = Number(bytes);
        if (!Number.isFinite(value) || value <= 0) {
            return '0 B';
        }

        const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
        let index = 0;
        let scaled = value;
        while (scaled >= 1024 && index < units.length - 1) {
            scaled /= 1024;
            index++;
        }

        const fraction = scaled >= 100 || index === 0 ? 0 : digits;
        return `${scaled.toFixed(fraction)} ${units[index]}`;
    }

    function formatRate(bytesPerSecond) {
        return `${formatBytes(bytesPerSecond)}/s`;
    }

    function formatPercent(value) {
        if (typeof value !== 'number' || !Number.isFinite(value)) {
            return '—';
        }

        return `${value.toFixed(1)}%`;
    }

    function formatUptime(seconds) {
        const total = Math.max(0, Math.floor(Number(seconds) || 0));
        const days = Math.floor(total / 86400);
        const hours = Math.floor((total % 86400) / 3600);
        const minutes = Math.floor((total % 3600) / 60);
        const secs = total % 60;
        if (days > 0) {
            return `${days} 天 ${String(hours).padStart(2, '0')}:${String(minutes).padStart(2, '0')}`;
        }

        return `${String(hours).padStart(2, '0')}:${String(minutes).padStart(2, '0')}:${String(secs).padStart(2, '0')}`;
    }

    function pad2(value) {
        return String(value).padStart(2, '0');
    }

    function formatTime(value) {
        const date = value instanceof Date ? value : new Date(value);
        if (Number.isNaN(date.getTime())) {
            return '—';
        }

        return `${pad2(date.getHours())}:${pad2(date.getMinutes())}`;
    }

    function formatDateTime(value) {
        const date = value instanceof Date ? value : new Date(value);
        if (Number.isNaN(date.getTime())) {
            return '—';
        }

        return `${pad2(date.getMonth() + 1)}-${pad2(date.getDate())} ${pad2(date.getHours())}:${pad2(date.getMinutes())}`;
    }

    function formatRange(points) {
        if (!Array.isArray(points) || points.length === 0) {
            return '—';
        }

        const first = points[0];
        const last = points[points.length - 1];
        return `${formatTime(first.T)} – ${formatTime(last.T)}`;
    }

    function setText(id, value) {
        const element = $(id);
        if (element) {
            element.textContent = value ?? '—';
        }
    }

    function niceMax(value) {
        if (!Number.isFinite(value) || value <= 0) {
            return 1;
        }

        const exponent = Math.floor(Math.log10(value));
        const base = Math.pow(10, exponent);
        const fraction = value / base;
        let nice;
        if (fraction <= 1) {
            nice = 1;
        } else if (fraction <= 2) {
            nice = 2;
        } else if (fraction <= 2.5) {
            nice = 2.5;
        } else if (fraction <= 5) {
            nice = 5;
        } else {
            nice = 10;
        }

        return nice * base;
    }

    async function requestJson(url, options = {}) {
        const request = { ...options, cache: 'no-store', headers: { ...(options.headers || {}) } };
        if (options.body && !request.headers['Content-Type']) {
            request.headers['Content-Type'] = 'application/json';
        }

        const response = await fetch(url, request);
        let data = null;
        try {
            data = await response.json();
        } catch {
            data = null;
        }

        if (!response.ok) {
            const error = new Error((data && (data.Error || data.Message)) || `HTTP ${response.status}`);
            error.status = response.status;
            error.data = data;
            throw error;
        }

        return data;
    }

    function toast(message, type = 'info', duration = 4200) {
        const host = $('toastHost');
        if (!host || !message) {
            return;
        }

        const item = document.createElement('div');
        item.className = `toast is-${type}`;
        const mark = document.createElement('span');
        mark.className = 'toast-mark';
        mark.textContent = type === 'success' ? '✓' : type === 'error' ? '!' : type === 'warning' ? '!' : 'i';
        const text = document.createElement('span');
        text.textContent = message;
        item.append(mark, text);
        host.appendChild(item);

        while (host.children.length > 4) {
            host.removeChild(host.firstElementChild);
        }

        window.setTimeout(() => {
            item.classList.add('is-leaving');
            window.setTimeout(() => item.remove(), 220);
        }, duration);
    }

    /* ------------------------------------------------------------ charts */

    function renderChart(svg, series, options) {
        if (!svg) {
            return;
        }

        const width = 600;
        const height = svg.viewBox && svg.viewBox.baseVal && svg.viewBox.baseVal.height ? svg.viewBox.baseVal.height : 150;
        const pad = { left: 2, right: 2, top: 10, bottom: 8 };
        const plotWidth = width - pad.left - pad.right;
        const plotHeight = height - pad.top - pad.bottom;
        const normalizedSeries = (series || []).map((item) => ({
            color: item.color,
            areaOpacity: item.areaOpacity ?? 0.18,
            points: (item.points || [])
                .map((point) => ({ value: Number(point.v ?? point.V) }))
                .filter((point) => Number.isFinite(point.value))
        }));

        const drawable = normalizedSeries.some((item) => item.points.length > 0);
        let grid = '';
        for (let index = 0; index <= 4; index++) {
            const y = pad.top + (plotHeight * index) / 4;
            const isBase = index === 4;
            grid += `<line class="chart-grid-line${isBase ? ' is-base' : ''}" x1="${pad.left}" y1="${y.toFixed(1)}" x2="${width - pad.right}" y2="${y.toFixed(1)}"></line>`;
        }

        if (!drawable) {
            svg.innerHTML = `${grid}<text class="chart-empty-label" x="${width / 2}" y="${height / 2 + 4}">等待采样数据…</text>`;
            return;
        }

        const allValues = normalizedSeries.flatMap((item) => item.points.map((point) => point.value));
        const maxValue = options && options.percent ? 100 : niceMax(Math.max(...allValues) * 1.08);
        const maxLength = Math.max(...normalizedSeries.map((item) => item.points.length), 1);
        const stepX = maxLength > 1 ? plotWidth / (maxLength - 1) : 0;

        let paths = '';
        normalizedSeries.forEach((item) => {
            if (item.points.length === 0) {
                return;
            }

            const coordinates = item.points.map((point, pointIndex) => {
                const x = maxLength === 1 ? pad.left + plotWidth / 2 : pad.left + stepX * pointIndex;
                const value = clamp(Number(point.value), 0, maxValue);
                const y = pad.top + plotHeight - (value / maxValue) * plotHeight;
                return [x, y];
            });

            const line = coordinates.map((coordinate, index) => `${index === 0 ? 'M' : 'L'}${coordinate[0].toFixed(1)} ${coordinate[1].toFixed(1)}`).join(' ');
            const last = coordinates[coordinates.length - 1];
            const first = coordinates[0];
            paths += `<path d="${line} L ${last[0].toFixed(1)} ${(pad.top + plotHeight).toFixed(1)} L ${first[0].toFixed(1)} ${(pad.top + plotHeight).toFixed(1)} Z" fill="${item.color}" fill-opacity="0.1" stroke="none"></path>`;
            paths += `<path d="${line}" fill="none" stroke="${item.color}" stroke-width="2" stroke-linejoin="miter" stroke-linecap="butt" vector-effect="non-scaling-stroke"></path>`;
        });

        svg.innerHTML = `${grid}${paths}`;
    }

    function setGauge(ring, textElement, value, circumference = 402.12) {
        if (!ring || !textElement) {
            return;
        }

        const valid = typeof value === 'number' && Number.isFinite(value);
        const percent = valid ? clamp(value, 0, 100) : 0;
        ring.style.strokeDashoffset = String(circumference * (1 - percent / 100));
        ring.classList.toggle('is-muted', !valid);
        ring.classList.toggle('is-warn', valid && percent >= 75 && percent < 90);
        ring.classList.toggle('is-critical', valid && percent >= 90);
        textElement.textContent = valid ? percent.toFixed(1) : '—';
        const suffix = textElement.parentElement ? textElement.parentElement.querySelector('em') : null;
        if (suffix) {
            suffix.style.display = valid ? '' : 'none';
        }
    }

    /* ------------------------------------------------------------ navigation */

    function currentPageFromHash() {
        const raw = (window.location.hash || '').replace(/^#\/?/, '').trim();
        return Object.prototype.hasOwnProperty.call(PAGE_META, raw) ? raw : 'home';
    }

    function switchPage(page, updateHash = true) {
        const target = Object.prototype.hasOwnProperty.call(PAGE_META, page) ? page : 'home';
        state.page = target;

        $$('.page').forEach((section) => {
            section.hidden = section.id !== `page-${target}`;
        });
        $$('.nav-item').forEach((button) => {
            const active = button.dataset.page === target;
            button.classList.toggle('is-active', active);
            button.setAttribute('aria-current', active ? 'page' : 'false');
        });

        setText('pageTitle', PAGE_META[target].title);
        if (updateHash && window.location.hash !== `#/${target}`) {
            window.history.replaceState(null, '', `#/${target}`);
        }

        if (target === 'disks') {
            fetchDisks();
        } else if (target === 'tools') {
            renderTools();
            if (state.tools.length === 0) {
                fetchTools();
            }
        }

        window.scrollTo({ top: 0, behavior: 'auto' });
    }

    function wireNavigation() {
        $$('.nav-item').forEach((button) => {
            button.addEventListener('click', () => switchPage(button.dataset.page));
        });
        $('refreshDisks').addEventListener('click', () => fetchDisks(true));
        window.addEventListener('hashchange', () => switchPage(currentPageFromHash(), false));
        if (!window.location.hash) {
            window.history.replaceState(null, '', '#/home');
        }
    }

    /* ------------------------------------------------------------ config */

    function applyConfig(config) {
        if (!config) {
            return;
        }

        const firstLoad = state.configVersion === -1;
        const changed = state.configVersion !== -1 && state.configVersion !== config.Version;
        state.configVersion = config.Version;

        document.title = config.Title || '运维看板';
        setText('brandTitle', config.Title || '运维看板');
        setText('sidePort', config.Port);
        const favicon = $('favicon');
        if (favicon && config.IconUrl && favicon.getAttribute('href') !== config.IconUrl) {
            favicon.href = config.IconUrl;
        }

        if (config.Notification) {
            setText('noticeText', config.Notification);
            $('noticeBanner').hidden = false;
        } else {
            $('noticeBanner').hidden = true;
        }

        setText('configStateText', `配置 v${config.Version} · 已加载`);
        const configState = $('configState');
        if (changed && configState) {
            closeModal('toolModal');
            configState.classList.add('is-reloading');
            window.clearTimeout(state.configFlashTimer);
            state.configFlashTimer = window.setTimeout(() => configState.classList.remove('is-reloading'), 1500);
            toast('配置已重新加载', 'success');
            fetchTools();
        }

        if (firstLoad) {
            fetchTools();
        }
    }

    /* ------------------------------------------------------------ overview */

    async function fetchOverview() {
        if (state.overviewInFlight) {
            return;
        }

        state.overviewInFlight = true;
        try {
            const data = await requestJson('/api/overview');
            state.overview = data;
            state.wasOnline = state.online;
            state.online = true;
            setConnection(true);
            renderOverview(data);
        } catch (error) {
            state.online = false;
            setConnection(false);
            if (state.wasOnline) {
                toast('与服务器的连接已中断，正在重试…', 'error', 5000);
            }
        } finally {
            state.overviewInFlight = false;
        }
    }

    function setConnection(online) {
        const pill = $('connPill');
        if (!pill) {
            return;
        }

        pill.classList.toggle('is-online', online);
        pill.classList.toggle('is-offline', !online);
        setText('connText', online ? '实时连接' : '连接中断');
        if (!online) {
            setText('configStateText', '无法连接服务器');
        }
    }

    function renderOverview(data) {
        applyConfig(data.Config);

        const host = data.Host || {};
        setText('hostName', host.HostName || '—');
        setText('sideHost', host.HostName || '—');
        const osLabel = String(host.OsName || '—').replace(/\s*\(Build[^)]*\)\s*$/i, '');
        setText('hostOs', osLabel);
        $('hostOs').title = host.OsName || '';
        setText('hostArch', host.Architecture || '—');
        setText('hostKernel', host.Kernel || '—');
        $('hostKernel').title = host.Kernel || '';
        setText('hostUptime', formatUptime(host.UptimeSeconds));
        setText('hostStarted', `启动于 ${formatDateTime(host.StartedAt)}`);
        setText('hostPid', `PID ${host.ProcessId ?? '—'}`);
        setText('hostPrivilege', host.IsElevated ? '管理员 / ROOT' : '受限权限');
        setText('sidePrivilege', host.IsElevated ? 'ADMIN' : 'LIMITED');
        $('privilegeBanner').hidden = Boolean(host.IsElevated);

        const cpu = data.Cpu || {};
        setText('cpuModel', cpu.Model || '未知处理器');
        setText('cpuCores', `${cpu.PhysicalCores ?? '—'} 核 / ${cpu.LogicalCores ?? '—'} 线程`);
        setText('cpuPhysical', cpu.PhysicalCores ?? '—');
        setText('cpuLogical', cpu.LogicalCores ?? '—');
        setText('cpuFreq', cpu.BaseFrequencyText || '—');
        setText('cpuArch', host.Architecture || '—');
        setText('cpuRange', formatRange(cpu.History));
        setGauge($('cpuRing'), $('cpuPct'), cpu.UsagePercent);
        renderChart($('cpuChart'), [{ points: cpu.History || [], color: '#0070C0' }], { percent: true, chartId: 'cpu' });

        const memory = data.Memory || {};
        setText('memSub', `${formatBytes(memory.UsedBytes)} / ${formatBytes(memory.TotalBytes)}`);
        setText('memTotalChip', formatBytes(memory.TotalBytes));
        setText('memTotal', formatBytes(memory.TotalBytes));
        setText('memUsed', formatBytes(memory.UsedBytes));
        setText('memAvailable', formatBytes(memory.AvailableBytes));
        setText('memSwap', memory.SwapTotalBytes > 0 ? `${formatBytes(memory.SwapUsedBytes)} / ${formatBytes(memory.SwapTotalBytes)}` : '未启用');
        setText('memRange', formatRange(memory.History));
        setGauge($('memRing'), $('memPct'), memory.UsagePercent);
        renderChart($('memChart'), [{ points: memory.History || [], color: '#0070C0' }], { percent: true, chartId: 'memory' });

        const network = data.Network || {};
        setText('netRx', formatRate(network.RxBytesPerSec));
        setText('netTx', formatRate(network.TxBytesPerSec));
        const networkHistory = network.History || [];
        const peak = networkHistory.reduce((current, point) => Math.max(current, point.Rx || 0, point.Tx || 0), 0);
        setText('netPeak', formatRate(peak));
        setText('netRange', formatRange(networkHistory));
        renderChart($('netChart'), [
            { points: networkHistory.map((point) => ({ v: point.Rx })), color: '#0070C0' },
            { points: networkHistory.map((point) => ({ v: point.Tx })), color: '#008272' }
        ], { percent: false, chartId: 'network' });

        updateGpuPanels(data.Gpus || []);
    }

    /* ------------------------------------------------------------ GPU panels */

    function createGpuPanel(gpu) {
        const panel = document.createElement('article');
        panel.className = 'panel panel-accent-cyan gpu-panel';
        panel.dataset.gpuId = gpu.Id;
        panel.dataset.chartId = `gpu${++state.gpuSequence}`;
        panel.innerHTML = `
            <div class="panel-head">
                <div class="panel-heading">
                    <span class="eyebrow">GRAPHICS</span>
                    <h2 data-ref="name">—</h2>
                    <p class="panel-sub" data-ref="sub">—</p>
                </div>
                <span class="chip" data-ref="chip">—</span>
            </div>
            <div class="panel-body">
                <div class="mini-gauges">
                    <div class="mini-gauge">
                        <svg viewBox="0 0 120 120" aria-hidden="true">
                            <circle class="gauge-track" cx="60" cy="60" r="50"></circle>
                            <circle class="gauge-value" data-ref="utilRing" cx="60" cy="60" r="50"></circle>
                        </svg>
                        <div class="mini-gauge-center"><strong data-ref="utilText">—</strong><em>%</em></div>
                        <small>GPU 利用率</small>
                    </div>
                    <div class="mini-gauge gauge-vram">
                        <svg viewBox="0 0 120 120" aria-hidden="true">
                            <circle class="gauge-track" cx="60" cy="60" r="50"></circle>
                            <circle class="gauge-value" data-ref="vramRing" cx="60" cy="60" r="50"></circle>
                        </svg>
                        <div class="mini-gauge-center"><strong data-ref="vramText">—</strong><em>%</em></div>
                        <small>显存占用</small>
                    </div>
                </div>
                <div class="gpu-stats">
                    <div class="gpu-stat"><span>显存使用</span><strong data-ref="vramUsage">—</strong></div>
                    <div class="gpu-stat"><span>显存总量</span><strong data-ref="vramTotal">—</strong></div>
                    <div class="gpu-stat"><span>驱动版本</span><strong data-ref="driver">—</strong></div>
                    <div class="gpu-stat"><span>总线位置</span><strong data-ref="bus">—</strong></div>
                </div>
            </div>
            <div class="chart-meta">
                <span class="gpu-legend"><i class="legend-dot"></i>GPU 利用率<i class="legend-dot legend-tx"></i>显存占用</span>
                <span data-ref="range">—</span>
            </div>
            <div class="chart chart-gpu"><svg class="chart-svg" data-ref="chart" viewBox="0 0 600 140" preserveAspectRatio="none" aria-hidden="true"></svg></div>
        `;

        panel.__refs = {};
        $$('[data-ref]', panel).forEach((element) => {
            panel.__refs[element.dataset.ref] = element;
        });
        return panel;
    }

    function updateGpuPanels(gpus) {
        const grid = $('gpuGrid');
        if (!grid) {
            return;
        }

        const ids = new Set(gpus.map((gpu) => gpu.Id));
        state.gpuPanels.forEach((panel, id) => {
            if (!ids.has(id)) {
                panel.remove();
                state.gpuPanels.delete(id);
            }
        });

        grid.classList.toggle('is-single', gpus.length === 1);
        const emptyState = grid.querySelector('.gpu-empty');
        if (gpus.length === 0) {
            if (!emptyState) {
                grid.innerHTML = `
                    <div class="gpu-empty">
                        <span class="empty-glyph">▣</span>
                        <div><h3>未检测到可监控的 GPU</h3><p>NVIDIA GPU 需要 nvidia-smi；Linux AMD GPU 需要 amdgpu 驱动暴露的 sysfs 计数器。</p></div>
                    </div>`;
            }
            return;
        }

        if (emptyState) {
            emptyState.remove();
        }

        gpus.forEach((gpu) => {
            let panel = state.gpuPanels.get(gpu.Id);
            if (!panel) {
                panel = createGpuPanel(gpu);
                state.gpuPanels.set(gpu.Id, panel);
            }

            grid.appendChild(panel);
            const refs = panel.__refs;
            setTextElement(refs.name, gpu.Name || '未知 GPU');
            const driver = gpu.DriverVersion ? `驱动 ${gpu.DriverVersion}` : '';
            setTextElement(refs.sub, [gpu.Vendor, driver].filter(Boolean).join(' · ') || '图形处理器');
            setTextElement(refs.chip, gpu.TotalVramBytes > 0 ? formatBytes(gpu.TotalVramBytes) : '显存未知');
            setGauge(refs.utilRing, refs.utilText, gpu.UtilizationPercent, 314.16);
            setGauge(refs.vramRing, refs.vramText, gpu.VramUsagePercent, 314.16);
            setTextElement(refs.vramUsage, gpu.TotalVramBytes > 0 ? `${formatBytes(gpu.UsedVramBytes)} / ${formatBytes(gpu.TotalVramBytes)}` : '不可用');
            setTextElement(refs.vramTotal, gpu.TotalVramBytes > 0 ? formatBytes(gpu.TotalVramBytes) : '未知');
            setTextElement(refs.driver, gpu.DriverVersion || '未知');
            setTextElement(refs.bus, gpu.BusId || '—');
            setTextElement(refs.range, formatRange(gpu.UsageHistory));

            renderChart(refs.chart, [
                { points: gpu.UsageHistory || [], color: '#0070C0' },
                { points: gpu.VramHistory || [], color: '#008272' }
            ], { percent: true, chartId: panel.dataset.chartId });
        });
    }

    function setTextElement(element, value) {
        if (element) {
            element.textContent = value ?? '—';
        }
    }

    /* ------------------------------------------------------------ disks */

    async function fetchDisks(force = false) {
        if (state.diskInFlight) {
            return;
        }

        state.diskInFlight = true;
        const refreshButton = $('refreshDisks');
        if (refreshButton && force) {
            refreshButton.disabled = true;
        }

        try {
            const data = await requestJson('/api/disks');
            state.disks = data;
            renderDisks(data);
        } catch (error) {
            toast(error.message || '读取磁盘信息失败', 'error');
        } finally {
            state.diskInFlight = false;
            if (refreshButton) {
                refreshButton.disabled = false;
            }
        }
    }

    function renderDisks(data) {
        setText('diskUpdated', `更新于 ${formatDateTime(data.RefreshedAt)}`);

        const volumes = data.Volumes || [];
        const total = volumes.reduce((sum, volume) => sum + (volume.TotalBytes || 0), 0);
        const used = volumes.reduce((sum, volume) => sum + (volume.UsedBytes || 0), 0);
        const free = volumes.reduce((sum, volume) => sum + (volume.FreeBytes || 0), 0);
        const summary = $('diskSummary');
        summary.innerHTML = `
            <div class="summary-card"><span>已挂载卷</span><strong>${volumes.length}</strong><small>${data.IsLinux ? 'Linux 挂载点' : 'Windows 驱动器'}</small></div>
            <div class="summary-card"><span>总容量</span><strong>${formatBytes(total)}</strong><small>所有卷合计</small></div>
            <div class="summary-card"><span>已使用</span><strong>${formatBytes(used)}</strong><small>${total > 0 ? ((used / total) * 100).toFixed(1) + '%' : '0%'} 占用率</small></div>
            <div class="summary-card"><span>剩余容量</span><strong>${formatBytes(free)}</strong><small>所有卷合计</small></div>
        `;

        setText('volumeSub', `${volumes.length} 个卷 · 总容量 ${formatBytes(total)}`);
        const container = $('volumeGrid');
        container.innerHTML = '';

        if (volumes.length === 0) {
            container.innerHTML = '<div class="empty-state"><span class="empty-glyph">▤</span><h3>未读取到已挂载卷</h3><p>请确认当前进程具有读取磁盘信息的权限。</p></div>';
        } else {
            volumes.forEach((volume) => container.appendChild(createVolumeCard(volume)));
        }

        renderUnmounted(data);
    }

    function createVolumeCard(volume) {
        const card = document.createElement('div');
        card.className = 'volume-card';
        const badge = driveBadge(volume);
        const usage = Number.isFinite(volume.UsagePercent) ? clamp(volume.UsagePercent, 0, 100) : 0;
        const usageClass = usage >= 90 ? ' is-critical' : usage >= 75 ? ' is-warn' : '';
        card.innerHTML = `
            <div class="volume-top">
                <span class="volume-badge${volume.FsType === 'btrfs' || volume.FsType === 'xfs' ? ' is-teal' : ''}">${escapeHtml(badge)}</span>
                <div class="volume-title">
                    <strong>${escapeHtml(volume.Name || volume.MountPoint)}</strong>
                    <span>${escapeHtml(volume.Model || '未知型号')}</span>
                </div>
                <span class="volume-percent">${usage.toFixed(1)}%</span>
            </div>
            <div class="volume-meta">
                <span>${escapeHtml(volume.FsType || '未知文件系统')}</span>
                ${volume.Label ? `<span>${escapeHtml(volume.Label)}</span>` : ''}
                ${volume.Device ? `<span>${escapeHtml(volume.Device)}</span>` : ''}
            </div>
            <div class="usage-bar${usageClass}"><i style="width:${Math.max(usage, 0.6).toFixed(2)}%"></i></div>
            <div class="volume-foot">
                <span>已用 <strong>${formatBytes(volume.UsedBytes)}</strong> / ${formatBytes(volume.TotalBytes)}</span>
                <span>可用 ${formatBytes(volume.FreeBytes)}</span>
            </div>
        `;
        return card;
    }

    function driveBadge(volume) {
        const name = String(volume.Name || volume.MountPoint || '?').trim();
        if (/^[A-Za-z]:$/.test(name)) {
            return name[0].toUpperCase();
        }
        if (name === '/') {
            return '/';
        }
        const parts = name.split('/').filter(Boolean);
        if (parts.length > 0) {
            return parts[parts.length - 1].slice(0, 2).toUpperCase();
        }
        return '?';
    }

    function renderUnmounted(data) {
        const panel = $('unmountedPanel');
        if (!data.IsLinux) {
            panel.hidden = true;
            return;
        }

        panel.hidden = false;
        const devices = data.UnmountedDevices || [];
        setText('unmountedCount', `${devices.length} 个设备`);
        const body = $('unmountedList');
        body.innerHTML = '';

        if (devices.length === 0) {
            const row = document.createElement('tr');
            const cell = document.createElement('td');
            cell.colSpan = 6;
            cell.className = 'align-right';
            cell.style.textAlign = 'center';
            cell.style.color = '#7A8DA0';
            cell.textContent = '当前没有检测到未挂载的块设备。';
            row.appendChild(cell);
            body.appendChild(row);
        } else {
            devices.forEach((device) => body.appendChild(createUnmountedRow(device, data.IsElevated)));
        }

        const noteParts = [];
        if (data.Note) {
            noteParts.push(data.Note);
        }
        if (!data.IsElevated) {
            noteParts.push('当前进程不是 root，挂载按钮不可用。');
        } else {
            noteParts.push('默认挂载点：/mnt/{设备节点}；高级模式可自定义 /mnt/ 下的子目录。');
        }
        setText('unmountedNote', noteParts.join(' '));
    }

    function createUnmountedRow(device, isElevated) {
        const row = document.createElement('tr');

        const deviceCell = document.createElement('td');
        deviceCell.className = 'device-cell';
        deviceCell.textContent = device.Device;

        const fsCell = document.createElement('td');
        fsCell.textContent = device.FsType || '—';

        const sizeCell = document.createElement('td');
        sizeCell.textContent = formatBytes(device.SizeBytes);

        const modelCell = document.createElement('td');
        modelCell.className = 'model-cell';
        modelCell.textContent = device.Model || '未知型号';

        const typeCell = document.createElement('td');
        typeCell.textContent = [device.Type, device.Transport].filter(Boolean).join(' / ') || '—';

        const actionCell = document.createElement('td');
        actionCell.className = 'align-right';
        const actions = document.createElement('span');
        actions.className = 'table-actions';

        const mountButton = document.createElement('button');
        mountButton.type = 'button';
        mountButton.className = 'btn-mini primary';
        mountButton.textContent = '挂载';
        mountButton.disabled = !isElevated;
        mountButton.title = isElevated ? `挂载到 /mnt/${defaultMountName(device.Device)}` : '需要 root 权限';
        mountButton.addEventListener('click', () => mountDevice(device.Device, null, mountButton));

        const advancedButton = document.createElement('button');
        advancedButton.type = 'button';
        advancedButton.className = 'btn-mini';
        advancedButton.textContent = '高级';
        advancedButton.disabled = !isElevated;
        advancedButton.addEventListener('click', () => openMountModal(device.Device));

        actions.append(mountButton, advancedButton);
        actionCell.appendChild(actions);
        row.append(deviceCell, fsCell, sizeCell, modelCell, typeCell, actionCell);
        return row;
    }

    function defaultMountName(device) {
        const parts = String(device || '').split('/');
        return parts[parts.length - 1] || 'data';
    }

    async function mountDevice(device, mountName, button) {
        if (button) {
            button.disabled = true;
        }

        try {
            const result = await requestJson('/api/disks/mount', {
                method: 'POST',
                body: JSON.stringify({ Device: device, MountName: mountName || null })
            });

            if (result.Success) {
                toast(result.Message || '挂载成功', 'success');
                closeModal('mountModal');
            } else {
                toast(result.Message + (result.Detail ? `：${result.Detail}` : ''), 'error', 6500);
            }
        } catch (error) {
            toast(error.message || '挂载失败', 'error', 6000);
        } finally {
            if (button) {
                button.disabled = false;
            }
            fetchDisks(true);
        }
    }

    /* ------------------------------------------------------------ tools */

    async function fetchTools() {
        try {
            const data = await requestJson('/api/tools');
            state.tools = data.Tools || [];
            state.toolsVersion = data.Version;
            renderTools();
        } catch (error) {
            // 概览轮询会负责连接状态提示，这里只记录。
            if (state.page === 'tools') {
                toast(error.message || '读取运维工具失败', 'error');
            }
        }
    }

    function renderTools() {
        const grid = $('toolGrid');
        const empty = $('toolEmpty');
        if (!grid) {
            return;
        }

        grid.innerHTML = '';
        setText('toolCount', `${state.tools.length} 个工具`);
        if (state.tools.length === 0) {
            empty.hidden = false;
            return;
        }

        empty.hidden = true;
        state.tools.forEach((tool) => {
            const tile = document.createElement('button');
            tile.type = 'button';
            tile.className = 'tool-tile';
            tile.setAttribute('aria-label', `运行运维工具：${tool.Name}`);
            tile.innerHTML = `
                <span class="tool-icon"><img src="${escapeHtml(safeIconUrl(tool.IconUrl))}" alt=""></span>
                <span class="tool-name">${escapeHtml(tool.Name || '未命名工具')}</span>
                <span class="tool-foot"><span>RUN TOOL</span><span class="tool-arrow">→</span></span>
            `;
            tile.addEventListener('click', () => openToolModal(tool));
            grid.appendChild(tile);
        });
    }

    function safeIconUrl(url) {
        const value = String(url || '');
        return value.startsWith('/api/icon?') ? value : '/api/icon?path=Icons%2Fsettings.png';
    }

    function openToolModal(tool) {
        state.activeTool = tool;
        setText('toolTitle', tool.Name || '运维工具');
        const icon = $('toolIcon');
        if (icon) {
            icon.src = safeIconUrl(tool.IconUrl);
            icon.alt = tool.Name || '';
        }

        const body = $('toolWidgets');
        body.innerHTML = '';
        let firstInput = null;
        let widgetCount = 0;

        (tool.Widgets || []).forEach((widget) => {
            if (widget.Type === 'TextBlock') {
                const block = document.createElement('div');
                block.className = 'widget-block widget-text';
                block.textContent = widget.Text || '';
                body.appendChild(block);
                widgetCount++;
                return;
            }

            if (widget.Type === 'TextBox') {
                const block = document.createElement('div');
                block.className = 'widget-block widget-field';
                const label = document.createElement('span');
                label.textContent = widget.ResultVar ? `变量 ${widget.ResultVar}` : '输入';
                const input = document.createElement('input');
                input.type = 'text';
                input.maxLength = 1024;
                input.value = widget.Text || '';
                input.autocomplete = 'off';
                input.spellcheck = false;
                input.dataset.var = widget.ResultVar || '';
                input.addEventListener('keydown', (event) => {
                    if (event.key === 'Enter') {
                        event.preventDefault();
                        submitTool();
                    }
                });
                block.append(label, input);
                body.appendChild(block);
                if (!firstInput) {
                    firstInput = input;
                }
                widgetCount++;
            }
        });

        if (widgetCount === 0) {
            const note = document.createElement('p');
            note.className = 'empty-widgets';
            note.textContent = '此工具无需输入参数，点击“确定”直接执行。';
            body.appendChild(note);
        }

        openModal('toolModal');
        if (firstInput) {
            window.setTimeout(() => {
                firstInput.focus();
                firstInput.select();
            }, 60);
        }
    }

    async function submitTool() {
        const tool = state.activeTool;
        if (!tool) {
            return;
        }

        const variables = {};
        $$('#toolWidgets input[data-var]').forEach((input) => {
            if (input.dataset.var) {
                variables[input.dataset.var] = input.value;
            }
        });

        const button = $('toolSubmit');
        const originalText = button.textContent;
        button.disabled = true;
        button.textContent = '执行中…';

        try {
            const result = await requestJson(`/api/tools/${tool.Index}/execute`, {
                method: 'POST',
                body: JSON.stringify({ Variables: variables })
            });

            closeModal('toolModal');
            handleToolResult(tool, result);
        } catch (error) {
            if (error.status === 429) {
                toast(error.message || '请求过于频繁，请稍后重试', 'warning', 5000);
            } else if (tool.PromptType === 'None') {
                toast(error.message || '执行请求失败', 'error', 5000);
            } else {
                closeModal('toolModal');
                showResult({
                    success: false,
                    title: '请求失败',
                    message: error.message || '执行请求失败',
                    output: error.data && error.data.Detail ? error.data.Detail : '',
                    promptType: tool.PromptType
                });
            }
        } finally {
            button.disabled = false;
            button.textContent = originalText;
        }
    }

    function handleToolResult(tool, result) {
        const success = Boolean(result.Success);
        const promptType = result.PromptType || tool.PromptType || 'IsSuccess';
        const rawOutput = (result.Steps || [])
            .map((step) => step.Output || '(无输出)')
            .join('\n\n');

        if (promptType === 'None') {
            // ResultPromptType = None：不弹出任何结果提示。
            return;
        }

        if (promptType === 'RawResult') {
            showResult({
                success,
                title: success ? '执行成功' : '执行失败',
                message: result.Message || '',
                output: rawOutput,
                promptType
            });
            return;
        }

        showResult({
            success,
            title: success ? '执行成功' : '执行失败',
            message: result.Message || (success ? '指令已成功执行。' : '指令执行失败。'),
            output: '',
            promptType
        });
    }

    function showResult(options) {
        const success = Boolean(options.success);
        const head = $('resultHead');
        head.classList.toggle('is-failure', !success);
        $('resultIcon').textContent = success ? '✓' : '×';
        setText('resultTitle', options.title || (success ? '执行成功' : '执行失败'));
        setText('resultMessage', options.message || '');
        setText('resultHint', options.promptType === 'RawResult' ? '模式：原始输出' : '模式：执行状态');

        const output = $('resultOutput');
        if (options.output) {
            output.textContent = options.output;
            output.hidden = false;
        } else {
            output.textContent = '';
            output.hidden = true;
        }

        openModal('resultModal');
    }

    /* ------------------------------------------------------------ modals */

    function openModal(id) {
        const modal = $(id);
        if (!modal) {
            return;
        }

        modal.hidden = false;
        document.body.style.overflow = 'hidden';
        const focusable = modal.querySelector('input, button:not([disabled])');
        if (focusable) {
            window.setTimeout(() => focusable.focus(), 60);
        }
    }

    function closeModal(id) {
        const modal = $(id);
        if (!modal) {
            return;
        }

        modal.hidden = true;
        if ($$('.modal-layer:not([hidden])').length === 0) {
            document.body.style.overflow = '';
        }
    }

    function closeTopModal() {
        const open = $$('.modal-layer:not([hidden])');
        if (open.length > 0) {
            closeModal(open[open.length - 1].id);
        }
    }

    function wireModals() {
        $('toolClose').addEventListener('click', () => closeModal('toolModal'));
        $('toolCancel').addEventListener('click', () => closeModal('toolModal'));
        $('toolSubmit').addEventListener('click', submitTool);

        $('resultClose').addEventListener('click', () => closeModal('resultModal'));
        $('resultCloseX').addEventListener('click', () => closeModal('resultModal'));

        $('mountCloseX').addEventListener('click', () => closeModal('mountModal'));
        $('mountCancel').addEventListener('click', () => closeModal('mountModal'));
        $('mountSubmit').addEventListener('click', submitMount);
        $('mountName').addEventListener('input', (event) => {
            const cleaned = event.target.value.replace(/[^A-Za-z0-9._-]/g, '').replace(/^[.-]+/, '');
            if (event.target.value !== cleaned) {
                event.target.value = cleaned;
            }
        });
        $('mountName').addEventListener('keydown', (event) => {
            if (event.key === 'Enter') {
                event.preventDefault();
                submitMount();
            }
        });

        $$('.modal-layer').forEach((layer) => {
            layer.addEventListener('mousedown', (event) => {
                if (event.target === layer) {
                    closeModal(layer.id);
                }
            });
        });

        document.addEventListener('keydown', (event) => {
            if (event.key === 'Escape') {
                closeTopModal();
            }
        });
    }

    function openMountModal(device) {
        state.mountDevice = device;
        setText('mountDevice', device);
        const input = $('mountName');
        input.value = defaultMountName(device).replace(/[^A-Za-z0-9._-]/g, '');
        openModal('mountModal');
        window.setTimeout(() => input.focus(), 80);
    }

    async function submitMount() {
        const device = state.mountDevice;
        const name = $('mountName').value.trim();
        if (!device) {
            closeModal('mountModal');
            return;
        }

        if (!name) {
            toast('请输入挂载点名称', 'warning');
            return;
        }

        const button = $('mountSubmit');
        button.disabled = true;
        button.textContent = '挂载中…';
        try {
            const result = await requestJson('/api/disks/mount', {
                method: 'POST',
                body: JSON.stringify({ Device: device, MountName: name })
            });

            if (result.Success) {
                toast(result.Message || '挂载成功', 'success');
                closeModal('mountModal');
            } else {
                toast(result.Message + (result.Detail ? `：${result.Detail}` : ''), 'error', 6500);
            }
        } catch (error) {
            toast(error.message || '挂载失败', 'error', 6000);
        } finally {
            button.disabled = false;
            button.textContent = '挂载';
            fetchDisks(true);
        }
    }

    /* ------------------------------------------------------------ clock */

    function updateClock() {
        const now = new Date();
        setText('clockTime', `${pad2(now.getHours())}:${pad2(now.getMinutes())}:${pad2(now.getSeconds())}`);
        const weekdays = ['周日', '周一', '周二', '周三', '周四', '周五', '周六'];
        setText('clockDate', `${now.getFullYear()}-${pad2(now.getMonth() + 1)}-${pad2(now.getDate())} ${weekdays[now.getDay()]}`);
    }

    /* ------------------------------------------------------------ init */

    function init() {
        wireNavigation();
        wireModals();
        updateClock();
        window.setInterval(updateClock, 1000);

        renderChart($('cpuChart'), [], { percent: true, chartId: 'cpu' });
        renderChart($('memChart'), [], { percent: true, chartId: 'memory' });
        renderChart($('netChart'), [], { percent: false, chartId: 'network' });

        switchPage(currentPageFromHash(), false);
        fetchOverview();
        fetchTools();
        state.overviewTimer = window.setInterval(fetchOverview, 2000);
        state.diskTimer = window.setInterval(() => {
            if (state.page === 'disks') {
                fetchDisks();
            }
        }, 5000);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();
