(() => {
    'use strict';

    const $ = (id) => document.getElementById(id);
    const $$ = (selector, root = document) => Array.from(root.querySelectorAll(selector));

    const PAGE_META = {
        home: { title: '主页', label: '主页' },
        disks: { title: '磁盘管理', label: '磁盘管理' },
        fileManager: { title: '文件管理', label: '文件管理', admin: true },
        processes: { title: '进程管理', label: '进程管理', admin: true },
        network: { title: '网络连接', label: '网络连接', admin: true },
        files: { title: '文件监控', label: '文件监控' },
        devices: { title: '设备管理', label: '设备管理' },
        userManagement: { title: '用户管理', label: '用户管理', admin: true },
        terminal: { title: '网页终端', label: '网页终端', admin: true },
        tools: { title: '运维工具', label: '运维工具' },
        tasks: { title: '任务队列', label: '任务队列', admin: true }
    };

    const RANGE_LABELS = {
        '10m': '10 分钟',
        '1h': '1 小时',
        '1d': '1 天',
        '3d': '3 天',
        '1w': '1 周'
    };

    const RANGE_POLL_MS = {
        '10m': 5000,
        '1h': 15000,
        '1d': 30000,
        '3d': 60000,
        '1w': 60000
    };

    const TEMPERATURE_COLORS = ['#0070C0', '#008272', '#D83B01', '#5C2D91', '#2B579A'];

    const state = {
        page: 'home',
        overview: null,
        history: null,
        range: '10m',
        adminMode: false,
        adminLoginInFlight: false,
        historyInFlight: false,
        historyPending: false,
        historyTimer: null,
        tools: [],
        toolsRequestSeq: 0,
        disks: null,
        processes: null,
        processSelected: new Set(),
        processMode: 'list',
        processFilter: '',
        processInterval: 25,
        processTimer: null,
        processInFlight: false,
        network: null,
        networkFilter: '',
        networkInterval: 25,
        networkTimer: null,
        networkInFlight: false,
        fileMonitors: null,
        fileInFlight: false,
        devices: null,
        deviceInFlight: false,
        deviceMode: 'list',
        deviceFilter: '',
        fileManager: null,
        fileManagerPath: '',
        fileManagerInFlight: false,
        fileManagerActionInFlight: false,
        fileManagerRoots: [],
        fileUploadTarget: '',
        filePermissionTarget: '',
        fileSelected: new Set(),
        fileOperationMode: '',
        fileOperationPaths: [],
        tasks: null,
        taskInFlight: false,
        taskTimer: null,
        terminalSocket: null,
        terminalConnected: false,
        terminalCwd: '',
        terminalHistory: [],
        terminalHistoryIndex: 0,
        userManagement: null,
        userManagementInFlight: false,
        userViewMode: 'users',
        userFilter: '',
        editingUserName: '',
        editingGroupName: '',
        deletingUser: null,
        mobileNavOpen: false,
        usagePath: '',
        usageRoot: '',
        usageTimer: null,
        usageInFlight: false,
        fileDetailId: '',
        configVersion: -1,
        toolsVersion: -1,
        activeTool: null,
        mountDevice: null,
        mountAdminMode: false,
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

    function formatFileDateTime(value) {
        const date = value instanceof Date ? value : new Date(value);
        if (Number.isNaN(date.getTime())) {
            return '—';
        }

        return `${date.getFullYear()}-${pad2(date.getMonth() + 1)}-${pad2(date.getDate())} ` +
            `${pad2(date.getHours())}:${pad2(date.getMinutes())}:${pad2(date.getSeconds())}`;
    }

    function formatRange(points) {
        if (!Array.isArray(points) || points.length === 0) {
            return '—';
        }

        const first = points[0];
        const last = points[points.length - 1];
        return `${formatTime(first.T)} – ${formatTime(last.T)}`;
    }

    function formatTemperature(value) {
        if (typeof value !== 'number' || !Number.isFinite(value)) {
            return '—';
        }

        return `${value.toFixed(1)} °C`;
    }

    function formatRangeSpan(from, to) {
        const tsFrom = new Date(from);
        const tsTo = new Date(to);
        if (Number.isNaN(tsFrom.getTime()) || Number.isNaN(tsTo.getTime())) {
            return '—';
        }

        const bShowDate = tsTo.getTime() - tsFrom.getTime() > 12 * 3600 * 1000;
        const sFrom = bShowDate
            ? `${pad2(tsFrom.getMonth() + 1)}-${pad2(tsFrom.getDate())} ${formatTime(tsFrom)}`
            : formatTime(tsFrom);
        const sTo = bShowDate
            ? `${pad2(tsTo.getMonth() + 1)}-${pad2(tsTo.getDate())} ${formatTime(tsTo)}`
            : formatTime(tsTo);
        return `${sFrom} – ${sTo}`;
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
        if (options.body && !(options.body instanceof FormData) && typeof options.body !== 'string' && !request.headers['Content-Type']) {
            request.headers['Content-Type'] = 'application/json';
        } else if (options.body && typeof options.body === 'string' && !request.headers['Content-Type']) {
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
        const normalizedSeries = (series || []).map((item, seriesIndex) => ({
            name: item.name || `系列 ${seriesIndex + 1}`,
            color: item.color || '#0070C0',
            format: item.format || (options && options.percent ? 'percent' : 'number'),
            areaOpacity: Number.isFinite(item.areaOpacity) ? item.areaOpacity : 0.1,
            points: (item.points || [])
                .map((point) => ({
                    value: Number(point.v ?? point.V),
                    time: Number(point.t ?? point.T)
                }))
                .filter((point) => Number.isFinite(point.value))
        }));

        const allValues = normalizedSeries.flatMap((item) => item.points.map((point) => point.value));
        const drawable = normalizedSeries.some((item) => item.points.length > 0);
        const maxValue = options && options.percent
            ? 100
            : allValues.length > 0
                ? niceMax(Math.max(...allValues) * 1.08)
                : options && options.axisKind === 'temperature' ? 100 : 1;

        updateChartAxis(svg, maxValue, options, height, pad, plotHeight);

        let grid = '';
        for (let index = 0; index <= 4; index++) {
            const y = pad.top + (plotHeight * index) / 4;
            const isBase = index === 4;
            grid += `<line class="chart-grid-line${isBase ? ' is-base' : ''}" x1="${pad.left}" y1="${y.toFixed(1)}" x2="${width - pad.right}" y2="${y.toFixed(1)}"></line>`;
        }

        if (!drawable) {
            svg.innerHTML = `${grid}<text class="chart-empty-label" x="${width / 2}" y="${height / 2 + 4}">${escapeHtml((options && options.emptyText) || '等待采样数据…')}</text>`;
            svg.__chartData = { series: [], width, spanMs: 0 };
            ensureChartInteraction(svg);
            return;
        }

        const maxLength = Math.max(...normalizedSeries.map((item) => item.points.length), 1);
        const stepX = maxLength > 1 ? plotWidth / (maxLength - 1) : 0;

        let dDomainFrom = Number(options && options.from);
        let dDomainTo = Number(options && options.to);
        if (!Number.isFinite(dDomainFrom) || !Number.isFinite(dDomainTo) || dDomainTo <= dDomainFrom) {
            const lstTimes = normalizedSeries
                .flatMap((item) => item.points.map((point) => point.time))
                .filter((time) => Number.isFinite(time));
            if (lstTimes.length > 0) {
                dDomainFrom = Math.min(...lstTimes);
                dDomainTo = Math.max(...lstTimes);
                if (dDomainTo <= dDomainFrom) {
                    dDomainTo = dDomainFrom + 1;
                }
            } else {
                dDomainFrom = Number.NaN;
                dDomainTo = Number.NaN;
            }
        }

        let paths = '';
        const renderedSeries = normalizedSeries.map((item) => {
            if (item.points.length === 0) {
                return { name: item.name, color: item.color, format: item.format, points: [] };
            }

            const lstPoints = item.points.map((point, pointIndex) => {
                const x = Number.isFinite(dDomainFrom) && Number.isFinite(dDomainTo) && Number.isFinite(point.time)
                    ? pad.left + clamp((point.time - dDomainFrom) / (dDomainTo - dDomainFrom), 0, 1) * plotWidth
                    : maxLength === 1 ? pad.left + plotWidth / 2 : pad.left + stepX * pointIndex;
                const value = clamp(Number(point.value), 0, maxValue);
                const y = pad.top + plotHeight - (value / maxValue) * plotHeight;
                return { value: point.value, time: point.time, x, y };
            });

            const line = lstPoints.map((point, index) => `${index === 0 ? 'M' : 'L'}${point.x.toFixed(1)} ${point.y.toFixed(1)}`).join(' ');
            const last = lstPoints[lstPoints.length - 1];
            const first = lstPoints[0];
            if (item.areaOpacity > 0) {
                paths += `<path d="${line} L ${last.x.toFixed(1)} ${(pad.top + plotHeight).toFixed(1)} L ${first.x.toFixed(1)} ${(pad.top + plotHeight).toFixed(1)} Z" fill="${item.color}" fill-opacity="${item.areaOpacity}" stroke="none"></path>`;
            }

            paths += `<path d="${line}" fill="none" stroke="${item.color}" stroke-width="2" stroke-linejoin="miter" stroke-linecap="butt" vector-effect="non-scaling-stroke"></path>`;
            return { name: item.name, color: item.color, format: item.format, points: lstPoints };
        });

        svg.innerHTML = `${grid}${paths}`;
        svg.__chartData = {
            series: renderedSeries,
            width,
            spanMs: Number.isFinite(dDomainFrom) && Number.isFinite(dDomainTo) ? dDomainTo - dDomainFrom : 0
        };
        ensureChartInteraction(svg);
    }

    function formatAxisValue(value, axisKind) {
        if (axisKind === 'percent') {
            return `${Math.round(value)}%`;
        }

        if (axisKind === 'temperature') {
            return `${Math.round(value)}°`;
        }

        if (axisKind === 'rate') {
            return `${formatBytes(value)}/s`;
        }

        if (!Number.isFinite(value)) {
            return '—';
        }

        if (Math.abs(value) >= 1000) {
            return value.toFixed(0);
        }

        return value.toFixed(value >= 10 ? 0 : 1);
    }

    function updateChartAxis(svg, maxValue, options, height, pad, plotHeight) {
        const container = svg.parentElement;
        if (!container) {
            return;
        }

        let axis = container.querySelector('.chart-axis');
        if (!axis) {
            axis = document.createElement('div');
            axis.className = 'chart-axis';
            axis.setAttribute('aria-hidden', 'true');
            container.appendChild(axis);
        }

        axis.innerHTML = '';
        const axisKind = (options && options.axisKind) || (options && options.percent ? 'percent' : 'number');
        for (let index = 0; index <= 4; index++) {
            const y = pad.top + (plotHeight * index) / 4;
            const value = maxValue * (1 - index / 4);
            const label = document.createElement('span');
            label.textContent = formatAxisValue(value, axisKind);
            label.style.top = `${clamp((y / height) * 100, 0, 100).toFixed(2)}%`;
            axis.appendChild(label);
        }
    }

    function ensureChartInteraction(svg) {
        if (svg.__chartBound) {
            return;
        }

        svg.__chartBound = true;
        const container = svg.parentElement;
        if (!container) {
            return;
        }

        let cursor = container.querySelector('.chart-cursor');
        if (!cursor) {
            cursor = document.createElement('div');
            cursor.className = 'chart-cursor';
            cursor.hidden = true;
            container.appendChild(cursor);
        }

        let tooltip = container.querySelector('.chart-tooltip');
        if (!tooltip) {
            tooltip = document.createElement('div');
            tooltip.className = 'chart-tooltip';
            tooltip.hidden = true;
            container.appendChild(tooltip);
        }

        const hide = () => {
            tooltip.hidden = true;
            cursor.hidden = true;
        };

        svg.__chartHideTooltip = hide;

        svg.addEventListener('pointermove', (event) => {
            const data = svg.__chartData;
            if (!data || !data.series || data.series.length === 0) {
                hide();
                return;
            }

            const rect = svg.getBoundingClientRect();
            if (rect.width <= 0) {
                hide();
                return;
            }

            const x = ((event.clientX - rect.left) / rect.width) * data.width;
            const lstRows = [];
            let dBestTime = Number.NaN;
            let dBestDistance = Number.POSITIVE_INFINITY;

            data.series.forEach((oSeries) => {
                let oBest = null;
                let dBestSeriesDistance = Number.POSITIVE_INFINITY;
                oSeries.points.forEach((oPoint) => {
                    const dDistance = Math.abs(oPoint.x - x);
                    if (dDistance < dBestSeriesDistance) {
                        dBestSeriesDistance = dDistance;
                        oBest = oPoint;
                    }
                });

                if (oBest) {
                    lstRows.push({
                        name: oSeries.name,
                        color: oSeries.color,
                        format: oSeries.format,
                        value: oBest.value,
                        time: oBest.time
                    });

                    if (dBestSeriesDistance < dBestDistance) {
                        dBestDistance = dBestSeriesDistance;
                        dBestTime = oBest.time;
                    }
                }
            });

            if (lstRows.length === 0) {
                hide();
                return;
            }

            tooltip.innerHTML = '';
            if (Number.isFinite(dBestTime)) {
                const time = document.createElement('div');
                time.className = 'chart-tooltip-time';
                time.textContent = formatTooltipTime(dBestTime, data.spanMs);
                tooltip.appendChild(time);
            }

            lstRows.forEach((oRow) => {
                const row = document.createElement('div');
                row.className = 'chart-tooltip-row';
                const dot = document.createElement('i');
                dot.className = 'chart-tooltip-dot';
                dot.style.background = oRow.color;
                const label = document.createElement('span');
                label.textContent = oRow.name;
                const value = document.createElement('strong');
                value.textContent = formatSeriesValue(oRow.value, oRow.format);
                row.append(dot, label, value);
                tooltip.appendChild(row);
            });

            const containerRect = container.getBoundingClientRect();
            const dPointerX = event.clientX - containerRect.left;
            const dPointerY = event.clientY - containerRect.top;

            tooltip.style.left = '0px';
            tooltip.style.top = '0px';
            tooltip.hidden = false;
            const dTooltipWidth = tooltip.offsetWidth;
            const dTooltipHeight = tooltip.offsetHeight;
            let dLeft = dPointerX + 14;
            if (dLeft + dTooltipWidth > container.clientWidth - 4) {
                dLeft = dPointerX - dTooltipWidth - 14;
            }

            let dTop = dPointerY - dTooltipHeight - 12;
            if (dTop < 4) {
                dTop = dPointerY + 16;
            }

            tooltip.style.left = `${clamp(dLeft, 4, Math.max(4, container.clientWidth - dTooltipWidth - 4)).toFixed(0)}px`;
            tooltip.style.top = `${clamp(dTop, 4, Math.max(4, container.clientHeight - dTooltipHeight - 4)).toFixed(0)}px`;

            cursor.style.left = `${dPointerX.toFixed(0)}px`;
            cursor.hidden = false;
        });

        svg.addEventListener('pointerleave', hide);
    }

    function formatSeriesValue(value, format) {
        if (format === 'percent') {
            return formatPercent(value);
        }

        if (format === 'rate') {
            return formatRate(value);
        }

        if (format === 'temperature') {
            return formatTemperature(value);
        }

        if (!Number.isFinite(value)) {
            return '—';
        }

        return Number(value).toFixed(2);
    }

    function formatTooltipTime(value, spanMs) {
        const date = new Date(value);
        if (Number.isNaN(date.getTime())) {
            return '—';
        }

        const sDate = spanMs > 12 * 3600 * 1000
            ? `${pad2(date.getMonth() + 1)}-${pad2(date.getDate())} `
            : '';
        const sTime = spanMs > 3600 * 1000
            ? `${pad2(date.getHours())}:${pad2(date.getMinutes())}`
            : `${pad2(date.getHours())}:${pad2(date.getMinutes())}:${pad2(date.getSeconds())}`;
        return `${sDate}${sTime}`;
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
        let target = Object.prototype.hasOwnProperty.call(PAGE_META, page) ? page : 'home';
        if (PAGE_META[target].admin && !state.adminMode) {
            target = 'home';
        }

        state.page = target;
        closeMobileNav();

        if (target !== 'processes') {
            stopProcessRefresh();
        }
        if (target !== 'network') {
            stopNetworkRefresh();
        }
        if (target !== 'tasks') {
            stopTaskPolling();
        }
        if (target !== 'terminal') {
            closeTerminal();
        }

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
        } else if (target === 'fileManager') {
            fetchFileManager(state.fileManagerPath);
        } else if (target === 'processes') {
            fetchProcesses();
            scheduleProcessRefresh();
            window.setTimeout(() => {
                if (state.page === 'processes' &&
                    state.processes &&
                    (state.processes.Processes || []).every((process) => !process.CpuPercent)) {
                    fetchProcesses(true);
                }
            }, 3000);
        } else if (target === 'network') {
            fetchNetwork();
            scheduleNetworkRefresh();
        } else if (target === 'files') {
            fetchFileMonitors();
        } else if (target === 'devices') {
            fetchDevices();
        } else if (target === 'userManagement') {
            fetchUserManagement();
        } else if (target === 'terminal') {
            connectTerminal();
        } else if (target === 'tasks') {
            fetchTasks();
            startTaskPolling();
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

    /* ------------------------------------------------------------ mobile nav */

    function openMobileNav() {
        if (window.innerWidth > 900) {
            return;
        }

        state.mobileNavOpen = true;
        $('sidebar')?.classList.add('is-open');
        const backdrop = $('navBackdrop');
        if (backdrop) {
            backdrop.hidden = false;
        }
        const toggle = $('menuToggle');
        if (toggle) {
            toggle.setAttribute('aria-expanded', 'true');
            toggle.setAttribute('aria-label', '关闭导航菜单');
        }
        document.body.classList.add('nav-open');
    }

    function closeMobileNav() {
        state.mobileNavOpen = false;
        $('sidebar')?.classList.remove('is-open');
        const backdrop = $('navBackdrop');
        if (backdrop) {
            backdrop.hidden = true;
        }
        const toggle = $('menuToggle');
        if (toggle) {
            toggle.setAttribute('aria-expanded', 'false');
            toggle.setAttribute('aria-label', '打开导航菜单');
        }
        document.body.classList.remove('nav-open');
    }

    function wireMobileNav() {
        $('menuToggle')?.addEventListener('click', () => {
            if (state.mobileNavOpen) {
                closeMobileNav();
            } else {
                openMobileNav();
            }
        });
        $('navBackdrop')?.addEventListener('click', closeMobileNav);
        window.addEventListener('resize', () => {
            if (window.innerWidth > 900) {
                closeMobileNav();
            }
        });
        document.addEventListener('keydown', (event) => {
            if (event.key === 'Escape' && state.mobileNavOpen) {
                closeMobileNav();
            }
        });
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
        const brandIcon = $('brandIcon');
        if (brandIcon && config.IconUrl) {
            const sVersionedIconUrl = `${config.IconUrl}${config.IconUrl.includes('?') ? '&' : '?'}v=${encodeURIComponent(config.Version ?? 0)}`;
            if (brandIcon.getAttribute('src') !== sVersionedIconUrl) {
                brandIcon.src = sVersionedIconUrl;
            }
        }

        const favicon = $('favicon');
        const sFaviconUrl = config.FavIconUrl || config.IconUrl;
        if (favicon && sFaviconUrl) {
            const sVersionedFaviconUrl = `${sFaviconUrl}${sFaviconUrl.includes('?') ? '&' : '?'}v=${encodeURIComponent(config.Version ?? 0)}`;
            if (favicon.getAttribute('href') !== sVersionedFaviconUrl) {
                favicon.href = sVersionedFaviconUrl;
            }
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

    /* ------------------------------------------------------------ admin mode */

    function applyAdminMode(bAdminMode, bRefresh = true) {
        const bChanged = state.adminMode !== bAdminMode;
        state.adminMode = bAdminMode;

        const label = $('adminStateLabel');
        const loginForm = $('adminLoginForm');
        const activePanel = $('adminActivePanel');
        if (label) {
            label.textContent = bAdminMode ? '已启用' : '未启用';
        }
        if (loginForm) {
            loginForm.hidden = bAdminMode;
        }
        if (activePanel) {
            activePanel.hidden = !bAdminMode;
        }

        $$('.nav-item[data-admin-only]').forEach((button) => {
            button.hidden = !bAdminMode;
        });
        const fileAdd = $('fileAdd');
        if (fileAdd) {
            fileAdd.hidden = !bAdminMode;
        }

        if (!bAdminMode) {
            state.processSelected.clear();
            if (PAGE_META[state.page] && PAGE_META[state.page].admin) {
                switchPage('home');
            }
            if (!$('usageModal').hidden) {
                closeUsageModal();
            }
            ['userModal', 'userDeleteModal', 'groupModal', 'fileUploadModal', 'filePermissionModal', 'fileMkdirModal', 'fileOperationModal'].forEach((id) => closeModal(id));
            state.deletingUser = null;
            stopTaskPolling();
            closeTerminal();
        }

        if (bChanged && bRefresh) {
            fetchTools();
            if (state.page === 'disks') {
                fetchDisks();
            } else if (state.page === 'files') {
                renderFileMonitors();
            }
        }
    }

    async function loginAdmin() {
        if (state.adminLoginInFlight) {
            return;
        }

        const input = $('adminPassword');
        const button = $('adminLoginButton');
        const password = input ? input.value : '';
        if (!password) {
            toast('请输入管理员密码', 'warning');
            if (input) {
                input.focus();
            }
            return;
        }

        state.adminLoginInFlight = true;
        if (button) {
            button.disabled = true;
        }

        try {
            const result = await requestJson('/api/admin/login', {
                method: 'POST',
                body: JSON.stringify({ Password: password })
            });

            if (input) {
                input.value = '';
            }

            if (result && result.Success) {
                applyAdminMode(true);
                closeMobileNav();
                fetchOverview();
                toast('已进入管理员模式', 'success');
            } else {
                toast((result && result.Message) || '管理员密码错误', 'error');
            }
        } catch (error) {
            toast(error.message || '管理员登录失败', 'error');
        } finally {
            state.adminLoginInFlight = false;
            if (button) {
                button.disabled = false;
            }
        }
    }

    async function logoutAdmin() {
        if (state.adminLoginInFlight) {
            return;
        }

        state.adminLoginInFlight = true;
        try {
            await requestJson('/api/admin/logout', {
                method: 'POST',
                body: '{}'
            });
            applyAdminMode(false);
            fetchOverview();
            toast('已退出管理员模式', 'info');
        } catch (error) {
            toast(error.message || '退出管理员模式失败', 'error');
        } finally {
            state.adminLoginInFlight = false;
        }
    }

    function wireAdminControls() {
        const button = $('adminLoginButton');
        const input = $('adminPassword');
        const logout = $('adminLogoutButton');
        if (button) {
            button.addEventListener('click', loginAdmin);
        }
        if (input) {
            input.addEventListener('keydown', (event) => {
                if (event.key === 'Enter') {
                    event.preventDefault();
                    loginAdmin();
                }
            });
        }
        if (logout) {
            logout.addEventListener('click', logoutAdmin);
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
            updateFileUploadLimitHint();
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
        applyAdminMode(Boolean(data.AdminMode));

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
        setText('cpuTemp', formatTemperature(cpu.TemperatureC));
        setGauge($('cpuRing'), $('cpuPct'), cpu.UsagePercent);

        const memory = data.Memory || {};
        setText('memSub', `${formatBytes(memory.UsedBytes)} / ${formatBytes(memory.TotalBytes)}`);
        setText('memTotalChip', formatBytes(memory.TotalBytes));
        setText('memTotal', formatBytes(memory.TotalBytes));
        setText('memUsed', formatBytes(memory.UsedBytes));
        setText('memAvailable', formatBytes(memory.AvailableBytes));
        setText('memSwap', memory.SwapTotalBytes > 0 ? `${formatBytes(memory.SwapUsedBytes)} / ${formatBytes(memory.SwapTotalBytes)}` : '未启用');
        setGauge($('memRing'), $('memPct'), memory.UsagePercent);

        const network = data.Network || {};
        setText('netRx', formatRate(network.RxBytesPerSec));
        setText('netTx', formatRate(network.TxBytesPerSec));

        updateGpuPanels(data.Gpus || []);
        renderTemperatureSummary(data.Gpus || []);
        renderAllCharts();
    }

    function getEffectiveHistory() {
        if (state.history) {
            return state.history;
        }

        const oOverview = state.overview;
        if (!oOverview) {
            return null;
        }

        const cpu = oOverview.Cpu || {};
        const memory = oOverview.Memory || {};
        const network = oOverview.Network || {};
        const lstTimes = []
            .concat((cpu.History || []).map((point) => point.T))
            .concat((memory.History || []).map((point) => point.T))
            .concat((network.History || []).map((point) => point.T))
            .filter((time) => Number.isFinite(time));

        const tsTo = lstTimes.length > 0 ? Math.max(...lstTimes) : Date.now();
        const tsFrom = lstTimes.length > 0 ? Math.min(...lstTimes) : tsTo - 10 * 60 * 1000;
        return {
            Range: '10m',
            From: new Date(tsFrom).toISOString(),
            To: new Date(tsTo).toISOString(),
            ResolutionSeconds: oOverview.SampleIntervalSeconds || 2,
            Cpu: cpu.History || [],
            CpuTemperature: cpu.TemperatureHistory || [],
            Memory: memory.History || [],
            Network: network.History || [],
            Gpus: (oOverview.Gpus || []).map((gpu) => ({
                Id: gpu.Id,
                Name: gpu.Name,
                Usage: gpu.UsageHistory || [],
                Vram: gpu.VramHistory || [],
                Temperature: gpu.TemperatureHistory || []
            }))
        };
    }

    function renderAllCharts() {
        if (!state.overview) {
            return;
        }

        const oHistory = getEffectiveHistory();
        if (!oHistory) {
            return;
        }

        const tsFrom = new Date(oHistory.From).getTime();
        const tsTo = new Date(oHistory.To).getTime();
        const sRangeText = formatRangeSpan(oHistory.From, oHistory.To);

        renderChart($('cpuChart'), [{ name: 'CPU', format: 'percent', points: oHistory.Cpu, color: '#0070C0' }], {
            percent: true,
            axisKind: 'percent',
            chartId: 'cpu',
            from: tsFrom,
            to: tsTo
        });
        setText('cpuRange', sRangeText);

        renderChart($('memChart'), [{ name: '内存', format: 'percent', points: oHistory.Memory, color: '#0070C0' }], {
            percent: true,
            axisKind: 'percent',
            chartId: 'memory',
            from: tsFrom,
            to: tsTo
        });
        setText('memRange', sRangeText);

        const lstNetworkHistory = oHistory.Network || [];
        renderChart($('netChart'), [
            {
                name: '接收',
                format: 'rate',
                points: lstNetworkHistory.map((point) => ({ t: point.T, v: point.Rx })),
                color: '#0070C0'
            },
            {
                name: '发送',
                format: 'rate',
                points: lstNetworkHistory.map((point) => ({ t: point.T, v: point.Tx })),
                color: '#008272'
            }
        ], {
            percent: false,
            axisKind: 'rate',
            chartId: 'network',
            from: tsFrom,
            to: tsTo
        });
        const dPeak = lstNetworkHistory.reduce((dCurrent, point) => Math.max(dCurrent, point.Rx || 0, point.Tx || 0), 0);
        const oCurrentNetwork = state.overview.Network || {};
        setText('netPeak', formatRate(Math.max(dPeak, oCurrentNetwork.RxBytesPerSec || 0, oCurrentNetwork.TxBytesPerSec || 0)));
        setText('netRange', sRangeText);

        const lstTemperatureSeries = [];
        if ((oHistory.CpuTemperature || []).length > 0) {
            lstTemperatureSeries.push({
                name: 'CPU',
                format: 'temperature',
                points: oHistory.CpuTemperature,
                color: TEMPERATURE_COLORS[0],
                areaOpacity: 0
            });
        }

        (state.overview.Gpus || []).forEach((gpu, index) => {
            const oGpuHistory = (oHistory.Gpus || []).find((item) => item.Id === gpu.Id);
            if (oGpuHistory && (oGpuHistory.Temperature || []).length > 0) {
                lstTemperatureSeries.push({
                    name: `GPU ${index + 1}`,
                    format: 'temperature',
                    points: oGpuHistory.Temperature,
                    color: TEMPERATURE_COLORS[(index + 1) % TEMPERATURE_COLORS.length],
                    areaOpacity: 0
                });
            }
        });

        renderChart($('tempChart'), lstTemperatureSeries, {
            percent: false,
            axisKind: 'temperature',
            chartId: 'temperature',
            from: tsFrom,
            to: tsTo,
            emptyText: hasAnyTemperature(state.overview)
                ? '该时间范围内暂无温度数据'
                : '该设备未公开温度传感器'
        });
        setText('tempRange', sRangeText);
    }

    function hasAnyTemperature(oOverview) {
        if (!oOverview) {
            return false;
        }

        if (oOverview.Cpu && typeof oOverview.Cpu.TemperatureC === 'number' && Number.isFinite(oOverview.Cpu.TemperatureC)) {
            return true;
        }

        return (oOverview.Gpus || []).some((gpu) => typeof gpu.TemperatureC === 'number' && Number.isFinite(gpu.TemperatureC));
    }

    function renderTemperatureSummary(gpus) {
        const oOverview = state.overview;
        if (!oOverview) {
            return;
        }

        const container = $('tempStats');
        const legend = $('tempLegend');
        if (!container || !legend) {
            return;
        }

        container.innerHTML = '';
        legend.innerHTML = '';

        const addTemperatureStat = (label, value, name, color) => {
            const block = document.createElement('div');
            block.className = 'temp-stat';
            if (typeof value !== 'number' || !Number.isFinite(value)) {
                block.classList.add('is-unavailable');
            }

            const title = document.createElement('span');
            title.textContent = label;
            const strong = document.createElement('strong');
            strong.textContent = formatTemperature(value);
            const small = document.createElement('small');
            small.textContent = name || '';
            block.append(title, strong, small);
            container.appendChild(block);

            const legendItem = document.createElement('span');
            const dot = document.createElement('i');
            dot.className = 'legend-dot';
            dot.style.background = color;
            legendItem.append(dot, document.createTextNode(label));
            legend.appendChild(legendItem);
        };

        addTemperatureStat(
            'CPU',
            oOverview.Cpu ? oOverview.Cpu.TemperatureC : null,
            oOverview.Cpu && oOverview.Cpu.TemperatureC == null ? '温度传感器不可用' : '处理器',
            TEMPERATURE_COLORS[0]
        );
        (gpus || []).forEach((gpu, index) => {
            addTemperatureStat(
                `GPU ${index + 1}`,
                gpu.TemperatureC,
                gpu.Name || '',
                TEMPERATURE_COLORS[(index + 1) % TEMPERATURE_COLORS.length]
            );
        });
    }

    /* ------------------------------------------------------------ history range */

    function updateRangeButtons() {
        $$('.range-btn').forEach((button) => {
            button.classList.toggle('is-active', button.dataset.range === state.range);
        });
    }

    function scheduleHistoryPolling() {
        if (state.historyTimer) {
            window.clearInterval(state.historyTimer);
        }

        const iPollMs = RANGE_POLL_MS[state.range] || 15000;
        state.historyTimer = window.setInterval(() => fetchHistory(), iPollMs);
    }

    async function fetchHistory() {
        if (state.historyInFlight) {
            state.historyPending = true;
            return;
        }

        const sRequestedRange = state.range;
        state.historyInFlight = true;
        setText('rangeStatus', '加载历史数据…');
        try {
            const data = await requestJson(`/api/history?range=${encodeURIComponent(sRequestedRange)}`);
            if (state.range === sRequestedRange) {
                state.history = data;
                renderAllCharts();
                if (state.overview) {
                    renderTemperatureSummary(state.overview.Gpus || []);
                    updateGpuPanels(state.overview.Gpus || []);
                }

                setText('rangeStatus', `${RANGE_LABELS[state.range] || state.range} · ${data.ResolutionSeconds ?? '—'} 秒/点 · 更新于 ${formatTime(new Date())}`);
            }
        } catch (error) {
            setText('rangeStatus', '历史数据加载失败');
        } finally {
            state.historyInFlight = false;
            if (state.historyPending) {
                state.historyPending = false;
                fetchHistory();
            }
        }
    }

    function selectRange(sRange, bFetch = true) {
        if (!Object.prototype.hasOwnProperty.call(RANGE_LABELS, sRange)) {
            return;
        }

        state.range = sRange;
        try {
            window.localStorage.setItem('dashboard.historyRange', sRange);
        } catch {
            // localStorage 可能被浏览器禁用。
        }

        updateRangeButtons();
        if (bFetch) {
            fetchHistory();
            scheduleHistoryPolling();
        }
    }

    function wireRangeControls() {
        const sSavedRange = (() => {
            try {
                return window.localStorage.getItem('dashboard.historyRange');
            } catch {
                return null;
            }
        })();

        if (sSavedRange && Object.prototype.hasOwnProperty.call(RANGE_LABELS, sSavedRange)) {
            state.range = sSavedRange;
        }

        updateRangeButtons();
        $$('.range-btn').forEach((button) => {
            button.addEventListener('click', () => {
                if (button.dataset.range === state.range) {
                    return;
                }

                selectRange(button.dataset.range);
            });
        });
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
                    <div class="gpu-stat"><span>温度</span><strong data-ref="temperature">—</strong></div>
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
            setTextElement(refs.temperature, formatTemperature(gpu.TemperatureC));
            setTextElement(refs.bus, gpu.BusId || '—');

            const oHistory = getEffectiveHistory();
            const oGpuHistory = oHistory ? (oHistory.Gpus || []).find((item) => item.Id === gpu.Id) : null;
            const lstUsage = oGpuHistory && oGpuHistory.Usage.length > 0 ? oGpuHistory.Usage : (gpu.UsageHistory || []);
            const lstVram = oGpuHistory && oGpuHistory.Vram.length > 0 ? oGpuHistory.Vram : (gpu.VramHistory || []);
            const tsFrom = oHistory ? new Date(oHistory.From).getTime() : undefined;
            const tsTo = oHistory ? new Date(oHistory.To).getTime() : undefined;

            setTextElement(refs.range, oHistory ? formatRangeSpan(oHistory.From, oHistory.To) : formatRange(lstUsage));
            renderChart(refs.chart, [
                { name: 'GPU 利用率', format: 'percent', points: lstUsage, color: '#0070C0' },
                { name: '显存占用', format: 'percent', points: lstVram, color: '#008272' }
            ], { percent: true, axisKind: 'percent', chartId: panel.dataset.chartId, from: tsFrom, to: tsTo });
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
            const data = await requestJson(force ? '/api/disks?refresh=1' : '/api/disks');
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
        card.tabIndex = 0;
        card.setAttribute('role', 'button');
        card.title = '点击查看磁盘详细信息';
        card.setAttribute('aria-label', `查看 ${volume.Name || volume.MountPoint} 的详细信息`);
        const badge = driveBadge(volume);
        const usage = Number.isFinite(volume.UsagePercent) ? clamp(volume.UsagePercent, 0, 100) : 0;
        const usageClass = usage >= 90 ? ' is-critical' : usage >= 75 ? ' is-warn' : '';
        const bCanUnmount = Boolean(
            state.adminMode &&
            state.disks &&
            state.disks.IsLinux &&
            state.disks.IsElevated &&
            volume.MountPoint &&
            !isProtectedMountPoint(volume.MountPoint)
        );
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
                <span class="volume-foot-actions">
                    ${state.adminMode ? '<button class="btn-mini volume-usage" type="button">占用</button>' : ''}
                    ${bCanUnmount ? '<button class="btn-mini danger volume-unmount" type="button">卸载</button>' : ''}
                    <span class="volume-detail">详情 ›</span>
                </span>
            </div>
        `;
        const openDetail = () => openDiskDetail(volume);
        card.addEventListener('click', openDetail);
        card.addEventListener('keydown', (event) => {
            if (event.target instanceof HTMLElement && event.target.closest('button')) {
                return;
            }

            if (event.key === 'Enter' || event.key === ' ') {
                event.preventDefault();
                openDetail();
            }
        });

        const unmountButton = card.querySelector('.volume-unmount');
        if (unmountButton) {
            unmountButton.addEventListener('click', (event) => {
                event.stopPropagation();
                unmountVolume(volume, unmountButton);
            });
            unmountButton.addEventListener('keydown', (event) => event.stopPropagation());
        }

        const usageButton = card.querySelector('.volume-usage');
        if (usageButton) {
            usageButton.addEventListener('click', (event) => {
                event.stopPropagation();
                openUsageModal(volume.MountPoint);
            });
            usageButton.addEventListener('keydown', (event) => event.stopPropagation());
        }

        return card;
    }

    function isProtectedMountPoint(sMountPoint) {
        return ['/', '/boot', '/boot/efi', '/proc', '/sys', '/dev'].includes(sMountPoint);
    }

    async function unmountVolume(volume, button) {
        const sMountPoint = volume.MountPoint || '';
        if (!sMountPoint) {
            return;
        }

        if (!window.confirm(`确定要卸载 ${sMountPoint}（${volume.Device || '未知设备'}）吗？\n请确认该磁盘当前没有被业务占用。`)) {
            return;
        }

        if (button) {
            button.disabled = true;
            button.textContent = '卸载中…';
        }

        try {
            const result = await requestJson('/api/disks/unmount', {
                method: 'POST',
                body: JSON.stringify({ Device: volume.Device, MountPoint: sMountPoint })
            });

            if (result && result.Success) {
                toast(result.Message || '卸载成功', 'success');
                fetchDisks(true);
            } else {
                toast((result && result.Message) || '卸载失败', 'error');
                if (button) {
                    button.disabled = false;
                    button.textContent = '卸载';
                }
            }
        } catch (error) {
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
                if (state.page === 'disks') {
                    fetchDisks();
                }
            }
            toast(error.message || '卸载失败', 'error');
            if (button) {
                button.disabled = false;
                button.textContent = '卸载';
            }
        }
    }

    async function openDiskDetail(volume) {
        setText('diskDetailTitle', volume.Name || volume.MountPoint || '磁盘详细信息');
        const loading = $('diskDetailLoading');
        const content = $('diskDetailContent');
        loading.hidden = false;
        loading.textContent = '正在读取磁盘与 SMART 信息…';
        content.hidden = true;
        openModal('diskModal');

        try {
            const data = await requestJson('/api/disks/detail', {
                method: 'POST',
                body: JSON.stringify({ Device: volume.Device, MountPoint: volume.MountPoint })
            });

            if (!data || !data.Success) {
                loading.textContent = (data && data.Message) || '读取磁盘详细信息失败。';
                return;
            }

            renderDiskDetail(data);
        } catch (error) {
            loading.textContent = error.message || '读取磁盘详细信息失败。';
        }
    }

    function renderDiskDetail(data) {
        const volume = data.Volume || {};
        const smart = data.Smart || {};
        $('diskDetailLoading').hidden = true;
        $('diskDetailContent').hidden = false;
        setText('diskDetailTitle', volume.Name || volume.MountPoint || '磁盘详细信息');

        const basicGrid = $('diskBasicGrid');
        basicGrid.innerHTML = '';
        addDetailItem(basicGrid, '挂载点 / 盘符', volume.MountPoint || volume.Name || '—');
        addDetailItem(basicGrid, '设备节点路径', data.DevicePath || volume.Device || '—');
        addDetailItem(basicGrid, '物理设备', data.PhysicalDevice || volume.Device || '—');
        addDetailItem(basicGrid, '型号', volume.Model || smart.Model || '未知型号');
        addDetailItem(basicGrid, '卷标', volume.Label || '—');
        addDetailItem(basicGrid, '文件系统', volume.FsType || '—');
        addDetailItem(basicGrid, '总容量', formatBytes(volume.TotalBytes));
        addDetailItem(basicGrid, '已使用 / 可用', `${formatBytes(volume.UsedBytes)} / ${formatBytes(volume.FreeBytes)}`);
        addDetailItem(basicGrid, '占用率', formatPercent(volume.UsagePercent));
        addDetailItem(basicGrid, '驱动器类型', volume.DriveType || '—');
        addDetailItem(basicGrid, '介质类型', smart.MediaType || '—');
        addDetailItem(basicGrid, '总线类型', smart.BusType || '—');

        const smartGrid = $('diskSmartGrid');
        smartGrid.innerHTML = '';
        addDetailItem(smartGrid, '健康状态', smart.Health || '未知');
        addDetailItem(smartGrid, '温度', formatTemperature(smart.TemperatureC));
        addDetailItem(smartGrid, '通电时长', formatPowerOnHours(smart.PowerOnHours));
        addDetailItem(smartGrid, '磨损度', typeof smart.WearPercent === 'number' ? `${smart.WearPercent.toFixed(0)}%` : '—');
        addDetailItem(smartGrid, '序列号', smart.SerialNumber || '—');
        addDetailItem(smartGrid, '固件版本', smart.FirmwareVersion || '—');
        addDetailItem(smartGrid, '读取错误', smart.ReadErrors != null ? String(smart.ReadErrors) : '—');
        addDetailItem(smartGrid, '写入错误', smart.WriteErrors != null ? String(smart.WriteErrors) : '—');

        const message = $('diskSmartMessage');
        if (smart.Message) {
            message.textContent = smart.Message;
            message.hidden = false;
        } else {
            message.textContent = '';
            message.hidden = true;
        }

        const attributes = Array.isArray(smart.Attributes) ? smart.Attributes : [];
        const attributeWrap = $('diskAttributeWrap');
        const attributeBody = $('diskAttributes');
        attributeBody.innerHTML = '';
        if (attributes.length > 0) {
            attributes.forEach((attribute) => {
                const row = document.createElement('tr');
                const values = [
                    attribute.Id != null ? String(attribute.Id) : '—',
                    attribute.Name || '—',
                    attribute.Value != null ? String(attribute.Value) : '—',
                    attribute.Worst != null ? String(attribute.Worst) : '—',
                    attribute.Threshold != null ? String(attribute.Threshold) : '—',
                    attribute.Raw || '—',
                    attribute.WhenFailed || '正常'
                ];
                values.forEach((value) => {
                    const cell = document.createElement('td');
                    cell.textContent = value;
                    row.appendChild(cell);
                });
                attributeBody.appendChild(row);
            });
            attributeWrap.hidden = false;
        } else {
            attributeWrap.hidden = true;
        }
    }

    function addDetailItem(container, label, value) {
        const item = document.createElement('div');
        item.className = 'detail-item';
        const title = document.createElement('span');
        title.textContent = label;
        const strong = document.createElement('strong');
        strong.textContent = value ?? '—';
        strong.title = value ?? '';
        item.append(title, strong);
        container.appendChild(item);
    }

    function formatPowerOnHours(value) {
        if (typeof value !== 'number' || !Number.isFinite(value)) {
            return '—';
        }

        const total = Math.max(0, Math.round(value));
        if (total < 24) {
            return `${total} 小时`;
        }

        const days = Math.floor(total / 24);
        const hours = total % 24;
        return `${days} 天 ${hours} 小时`;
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
        } else if (state.adminMode) {
            noteParts.push('默认挂载点：/mnt/{设备节点}；管理员模式下的“高级”可输入任意绝对路径。');
        } else {
            noteParts.push('默认挂载点：/mnt/{设备节点}；高级模式可自定义 /mnt/ 下的子目录，任意路径需要管理员模式。');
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

    /* ------------------------------------------------------------ processes */

    function stopProcessRefresh() {
        if (state.processTimer) {
            window.clearInterval(state.processTimer);
            state.processTimer = null;
        }
    }

    function scheduleProcessRefresh() {
        stopProcessRefresh();
        if (state.processInterval <= 0) {
            return;
        }

        state.processTimer = window.setInterval(() => {
            if (state.page === 'processes') {
                fetchProcesses();
            }
        }, state.processInterval * 1000);
    }

    async function fetchProcesses(force = false) {
        if (state.processInFlight) {
            return;
        }

        state.processInFlight = true;
        try {
            const data = await requestJson(force ? '/api/processes?refresh=1' : '/api/processes');
            state.processes = data;
            const setPids = new Set((data.Processes || []).map((process) => process.Pid));
            state.processSelected.forEach((pid) => {
                if (!setPids.has(pid)) {
                    state.processSelected.delete(pid);
                }
            });
            renderProcesses();
        } catch (error) {
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            } else {
                toast(error.message || '读取进程列表失败', 'error');
            }
        } finally {
            state.processInFlight = false;
        }
    }

    function renderProcesses() {
        const container = $('procList');
        if (!container) {
            return;
        }

        const data = state.processes;
        const allProcesses = data && Array.isArray(data.Processes) ? data.Processes : [];
        const filter = state.processFilter.toLowerCase();
        const filtered = allProcesses.filter((process) => {
            if (!filter) {
                return true;
            }

            return [process.Pid, process.Name, process.User, process.ExecutablePath, process.CommandLine]
                .some((value) => String(value ?? '').toLowerCase().includes(filter));
        });

        container.innerHTML = '';
        const rows = state.processMode === 'tree'
            ? buildProcessTreeRows(allProcesses, filtered)
            : filtered.map((process) => ({ process, depth: 0 }));

        if (rows.length === 0) {
            const row = document.createElement('tr');
            const cell = document.createElement('td');
            cell.colSpan = 8;
            cell.className = 'align-right';
            cell.style.textAlign = 'center';
            cell.style.color = '#7A8DA0';
            cell.textContent = allProcesses.length === 0 ? '当前没有读取到进程。' : '没有匹配的进程。';
            row.appendChild(cell);
            container.appendChild(row);
        } else {
            rows.forEach(({ process, depth }) => {
                const row = document.createElement('tr');

                const checkCell = document.createElement('td');
                checkCell.className = 'check-cell';
                const checkbox = document.createElement('input');
                checkbox.type = 'checkbox';
                checkbox.checked = state.processSelected.has(process.Pid);
                checkbox.dataset.pid = String(process.Pid);
                checkbox.setAttribute('aria-label', `选择 ${process.Name} (${process.Pid})`);
                checkbox.addEventListener('change', () => {
                    if (checkbox.checked) {
                        state.processSelected.add(process.Pid);
                    } else {
                        state.processSelected.delete(process.Pid);
                    }
                    updateProcessSelection();
                });
                checkCell.appendChild(checkbox);

                const pidCell = createCell(String(process.Pid), 'mono');
                const nameCell = document.createElement('td');
                if (depth > 0) {
                    const indent = document.createElement('span');
                    indent.className = 'process-tree-indent';
                    indent.textContent = `${'  '.repeat(depth)}└ `;
                    nameCell.appendChild(indent);
                }
                const name = document.createElement('span');
                name.textContent = process.Name || '—';
                name.title = process.Name || '';
                nameCell.appendChild(name);

                const userCell = createCell(process.User || '—');
                const cpuCell = createCell(formatPercent(process.CpuPercent), 'mono');
                const memoryCell = createCell(formatBytes(process.MemoryBytes), 'mono');
                const pathCell = createCell(process.ExecutablePath || '—', 'mono table-path');
                pathCell.title = process.ExecutablePath || '';
                const commandCell = createCell(process.CommandLine || '—', 'mono table-command');
                commandCell.title = process.CommandLine || '';

                row.append(checkCell, pidCell, nameCell, userCell, cpuCell, memoryCell, pathCell, commandCell);
                container.appendChild(row);
            });
        }

        setText('procSummary', '');
        const summary = $('procSummary');
        if (summary) {
            summary.innerHTML = `
                <div class="summary-card"><span>进程总数</span><strong>${allProcesses.length}</strong><small>当前系统进程</small></div>
                <div class="summary-card"><span>已选择</span><strong id="procSelectedCount">${state.processSelected.size}</strong><small>批量结束目标</small></div>
                <div class="summary-card"><span>显示模式</span><strong>${state.processMode === 'tree' ? '进程树' : '列表'}</strong><small>${state.processInterval > 0 ? `${state.processInterval} 秒刷新` : '暂停刷新'}</small></div>
                <div class="summary-card"><span>最后刷新</span><strong>${data && data.RefreshedAt ? formatTime(data.RefreshedAt) : '—'}</strong><small>${data && data.Note ? escapeHtml(data.Note) : 'CPU 为相邻采样差值'}</small></div>
            `;
        }

        setText('procNote', data && data.Note ? data.Note : (data ? `共 ${allProcesses.length} 个进程，CPU 百分比按相邻两次采样计算。` : '尚未读取进程。'));
        const selectAll = $('procSelectAll');
        if (selectAll) {
            const visiblePids = rows.map(({ process }) => process.Pid);
            selectAll.checked = visiblePids.length > 0 && visiblePids.every((pid) => state.processSelected.has(pid));
        }
        updateProcessSelection();
    }

    function buildProcessTreeRows(allProcesses, filtered) {
        const map = new Map(allProcesses.map((process) => [process.Pid, process]));
        const children = new Map();
        const roots = [];
        allProcesses.forEach((process) => {
            const parent = map.get(process.ParentPid);
            if (parent && parent.Pid !== process.Pid) {
                if (!children.has(parent.Pid)) {
                    children.set(parent.Pid, []);
                }
                children.get(parent.Pid).push(process);
            } else {
                roots.push(process);
            }
        });

        const byName = (a, b) => String(a.Name || '').localeCompare(String(b.Name || ''));
        roots.sort(byName);
        children.forEach((list) => list.sort(byName));

        const visible = new Set(filtered.map((process) => process.Pid));
        const includeAncestors = (process) => {
            let parentPid = process.ParentPid;
            const guard = new Set();
            while (parentPid && map.has(parentPid) && !guard.has(parentPid)) {
                guard.add(parentPid);
                visible.add(parentPid);
                parentPid = map.get(parentPid).ParentPid;
            }
        };
        filtered.forEach(includeAncestors);

        const result = [];
        const visited = new Set();
        const walk = (process, depth) => {
            if (visited.has(process.Pid)) {
                return;
            }
            visited.add(process.Pid);
            if (visible.has(process.Pid)) {
                result.push({ process, depth });
            }
            (children.get(process.Pid) || []).forEach((child) => walk(child, depth + 1));
        };
        roots.forEach((root) => walk(root, 0));
        allProcesses.forEach((process) => {
            if (!visited.has(process.Pid)) {
                walk(process, 0);
            }
        });

        return result;
    }

    function updateProcessSelection() {
        const count = state.processSelected.size;
        const button = $('procKill');
        if (button) {
            button.disabled = count === 0;
            button.textContent = count > 0 ? `结束进程 (${count})` : '结束进程';
        }
        setText('procSelectedCount', count);
    }

    async function killSelectedProcesses() {
        const pids = Array.from(state.processSelected);
        if (pids.length === 0) {
            return;
        }

        if (!window.confirm(`确定要结束选中的 ${pids.length} 个进程吗？\n该操作可能造成业务中断。`)) {
            return;
        }

        const button = $('procKill');
        if (button) {
            button.disabled = true;
        }

        try {
            const result = await requestJson('/api/processes/kill', {
                method: 'POST',
                body: JSON.stringify({ Pids: pids })
            });
            toast(result.Message || '已处理结束请求', result.Success ? 'success' : 'error');
            state.processSelected.clear();
            fetchProcesses(true);
        } catch (error) {
            toast(error.message || '结束进程失败', 'error');
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            }
            updateProcessSelection();
        }
    }

    /* ------------------------------------------------------------ network */

    function stopNetworkRefresh() {
        if (state.networkTimer) {
            window.clearInterval(state.networkTimer);
            state.networkTimer = null;
        }
    }

    function scheduleNetworkRefresh() {
        stopNetworkRefresh();
        if (state.networkInterval <= 0) {
            return;
        }

        state.networkTimer = window.setInterval(() => {
            if (state.page === 'network') {
                fetchNetwork();
            }
        }, state.networkInterval * 1000);
    }

    async function fetchNetwork(force = false) {
        if (state.networkInFlight) {
            return;
        }

        state.networkInFlight = true;
        try {
            const data = await requestJson(force ? '/api/network?refresh=1' : '/api/network');
            state.network = data;
            renderNetwork();
        } catch (error) {
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            } else {
                toast(error.message || '读取网络连接失败', 'error');
            }
        } finally {
            state.networkInFlight = false;
        }
    }

    function renderNetwork() {
        const container = $('netList');
        if (!container) {
            return;
        }

        const data = state.network;
        const allConnections = data && Array.isArray(data.Connections) ? data.Connections : [];
        const filter = state.networkFilter.toLowerCase();
        const connections = allConnections.filter((connection) => {
            if (!filter) {
                return true;
            }

            return [connection.ProcessName, connection.Pid, connection.Protocol, connection.Direction,
                connection.LocalAddress, connection.LocalPort, connection.RemoteAddress, connection.RemotePort, connection.State]
                .some((value) => String(value ?? '').toLowerCase().includes(filter));
        });

        container.innerHTML = '';
        if (connections.length === 0) {
            const row = document.createElement('tr');
            const cell = document.createElement('td');
            cell.colSpan = 7;
            cell.style.textAlign = 'center';
            cell.style.color = '#7A8DA0';
            cell.textContent = allConnections.length === 0 ? '当前没有读取到网络连接。' : '没有匹配的连接。';
            row.appendChild(cell);
            container.appendChild(row);
        } else {
            connections.forEach((connection) => {
                const row = document.createElement('tr');
                row.append(
                    createCell(connection.Protocol || '—', 'mono'),
                    createDirectionCell(connection.Direction),
                    createCell(connection.ProcessName || '—'),
                    createCell(String(connection.Pid || '—'), 'mono'),
                    createCell(formatEndpoint(connection.LocalAddress, connection.LocalPort), 'mono'),
                    createCell(formatEndpoint(connection.RemoteAddress, connection.RemotePort), 'mono'),
                    createCell(connection.State || '—')
                );
                container.appendChild(row);
            });
        }

        const summary = $('netSummary');
        if (summary) {
            const listenCount = allConnections.filter((connection) => connection.Direction === '监听').length;
            const establishedCount = allConnections.filter((connection) => ['入站', '出站'].includes(connection.Direction)).length;
            summary.innerHTML = `
                <div class="summary-card"><span>连接总数</span><strong>${allConnections.length}</strong><small>TCP + UDP</small></div>
                <div class="summary-card"><span>监听</span><strong>${listenCount}</strong><small>本地监听端点</small></div>
                <div class="summary-card"><span>已建立</span><strong>${establishedCount}</strong><small>入站 / 出站</small></div>
                <div class="summary-card"><span>最后刷新</span><strong>${data && data.RefreshedAt ? formatTime(data.RefreshedAt) : '—'}</strong><small>${state.networkInterval > 0 ? `${state.networkInterval} 秒刷新` : '暂停刷新'}</small></div>
            `;
        }

        setText('netNote', data && data.Note ? data.Note : `共 ${allConnections.length} 条连接，方向按监听端口和状态推断。`);
    }

    function createDirectionCell(direction) {
        const cell = document.createElement('td');
        const pill = document.createElement('span');
        pill.className = 'status-pill';
        if (direction === '监听') {
            pill.classList.add('is-good');
        } else if (direction === '入站') {
            pill.classList.add('is-bad');
        }
        pill.textContent = direction || '—';
        cell.appendChild(pill);
        return cell;
    }

    function formatEndpoint(address, port) {
        const sAddress = String(address || '').trim();
        if (!sAddress && !port) {
            return '—';
        }

        const sHost = sAddress.includes(':') && !sAddress.startsWith('[') ? `[${sAddress}]` : sAddress;
        return port ? `${sHost}:${port}` : sHost;
    }

    /* ------------------------------------------------------------ file monitors */

    async function fetchFileMonitors(force = false) {
        if (state.fileInFlight) {
            return;
        }

        state.fileInFlight = true;
        try {
            const data = await requestJson(force ? '/api/filemonitors?refresh=1' : '/api/filemonitors');
            state.fileMonitors = data;
            renderFileMonitors();
        } catch (error) {
            toast(error.message || '读取文件监控失败', 'error');
        } finally {
            state.fileInFlight = false;
        }
    }

    function renderFileMonitors() {
        const container = $('fileList');
        if (!container) {
            return;
        }

        const data = state.fileMonitors;
        const monitors = data && Array.isArray(data.Monitors) ? data.Monitors : [];
        setText('fileUpdated', data && data.RefreshedAt ? `更新于 ${formatDateTime(data.RefreshedAt)}` : '—');
        const fileAdd = $('fileAdd');
        if (fileAdd) {
            fileAdd.hidden = !state.adminMode;
        }

        container.innerHTML = '';
        if (monitors.length === 0) {
            const row = document.createElement('tr');
            const cell = document.createElement('td');
            cell.colSpan = 7;
            cell.style.textAlign = 'center';
            cell.style.color = '#7A8DA0';
            cell.textContent = state.adminMode ? '尚未添加监控对象。点击“新增监控”开始。' : '尚未添加监控对象。';
            row.appendChild(cell);
            container.appendChild(row);
        } else {
            monitors.forEach((monitor) => {
                const row = document.createElement('tr');
                const pathCell = createCell(monitor.Path || '—', 'mono table-path');
                pathCell.title = monitor.Path || '';
                const keywordCell = createCell(monitor.Keyword || '—', 'mono');
                const modeCell = createCell(monitor.Wildcard ? '通配符' : '文本');
                const hitsCell = createCell(String(monitor.Hits ?? 0), 'mono');
                const statusCell = document.createElement('td');
                const status = document.createElement('span');
                status.className = 'status-pill';
                if (monitor.Error) {
                    status.classList.add('is-bad');
                    status.textContent = monitor.Error;
                    status.title = monitor.Error;
                } else if (!monitor.Exists) {
                    status.classList.add('is-bad');
                    status.textContent = '文件不存在';
                } else {
                    status.classList.add('is-good');
                    status.textContent = monitor.Truncated ? '已截断' : '正常';
                }
                statusCell.appendChild(status);
                const scannedCell = createCell(monitor.ScannedAt ? formatDateTime(monitor.ScannedAt) : '—');

                const actionCell = document.createElement('td');
                actionCell.className = 'align-right';
                const actions = document.createElement('span');
                actions.className = 'table-actions';
                const detailButton = document.createElement('button');
                detailButton.type = 'button';
                detailButton.className = 'btn-mini';
                detailButton.textContent = '详情';
                detailButton.addEventListener('click', () => openFileDetail(monitor.Id));
                actions.appendChild(detailButton);

                if (state.adminMode) {
                    const deleteButton = document.createElement('button');
                    deleteButton.type = 'button';
                    deleteButton.className = 'btn-mini danger';
                    deleteButton.textContent = '删除';
                    deleteButton.addEventListener('click', () => deleteFileMonitor(monitor.Id));
                    actions.appendChild(deleteButton);
                }
                actionCell.appendChild(actions);

                row.append(pathCell, keywordCell, modeCell, hitsCell, statusCell, scannedCell, actionCell);
                container.appendChild(row);
            });
        }

        const summary = $('fileSummary');
        if (summary) {
            summary.innerHTML = `
                <div class="summary-card"><span>监控文件</span><strong>${data ? data.MonitorCount : 0}</strong><small>配置对象数量</small></div>
                <div class="summary-card"><span>命中行数</span><strong>${data ? data.TotalHits : 0}</strong><small>所有关键字合计</small></div>
                <div class="summary-card"><span>异常对象</span><strong>${data ? data.ErrorCount : 0}</strong><small>文件缺失或读取失败</small></div>
                <div class="summary-card"><span>最近扫描</span><strong>${data && data.RefreshedAt ? formatTime(data.RefreshedAt) : '—'}</strong><small>结果缓存 10 秒</small></div>
            `;
        }

        setText('fileNote', data ? `监控配置持久化于 Data/file-monitors.json；最多保留前 500 行命中详情。` : '—');
    }

    function openFileAddModal() {
        if (!state.adminMode) {
            return;
        }

        $('filePath').value = '';
        $('fileKeyword').value = '';
        $('fileWildcard').checked = false;
        openModal('fileAddModal');
        window.setTimeout(() => $('filePath').focus(), 80);
    }

    async function submitFileMonitor() {
        const sPath = $('filePath').value.trim();
        const sKeyword = $('fileKeyword').value.trim();
        if (!sPath) {
            toast('请输入文件路径', 'warning');
            return;
        }
        if (!sKeyword) {
            toast('请输入关键字', 'warning');
            return;
        }

        const button = $('fileAddSubmit');
        button.disabled = true;
        button.textContent = '添加中…';
        try {
            const result = await requestJson('/api/filemonitors', {
                method: 'POST',
                body: JSON.stringify({
                    Path: sPath,
                    Keyword: sKeyword,
                    Wildcard: $('fileWildcard').checked
                })
            });
            if (result.Success) {
                toast(result.Message || '已添加监控对象', 'success');
                closeModal('fileAddModal');
                fetchFileMonitors(true);
            } else {
                toast(result.Message || '添加失败', 'error');
            }
        } catch (error) {
            toast(error.message || '添加监控对象失败', 'error');
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            }
        } finally {
            button.disabled = false;
            button.textContent = '添加';
        }
    }

    async function deleteFileMonitor(id) {
        if (!id || !window.confirm('确定删除该文件监控对象吗？')) {
            return;
        }

        try {
            await requestJson(`/api/filemonitors/${encodeURIComponent(id)}`, { method: 'DELETE' });
            toast('已删除监控对象', 'success');
            fetchFileMonitors(true);
        } catch (error) {
            toast(error.message || '删除失败', 'error');
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            }
        }
    }

    async function openFileDetail(id) {
        state.fileDetailId = id;
        setText('fileDetailTitle', '命中详情');
        setText('fileDetailPath', '正在读取…');
        setText('fileDetailMeta', '—');
        $('fileDetailLines').innerHTML = '';
        openModal('fileDetailModal');

        try {
            const data = await requestJson(`/api/filemonitors/${encodeURIComponent(id)}`);
            setText('fileDetailTitle', data.Path || '命中详情');
            setText('fileDetailPath', data.Path || '—');
            const meta = data.Error
                ? `错误：${data.Error}`
                : `关键字：${data.Keyword || '—'} · 命中 ${data.Hits ?? 0} 行${data.Truncated ? ' · 结果已截断' : ''}`;
            setText('fileDetailMeta', meta);

            const body = $('fileDetailLines');
            body.innerHTML = '';
            const hits = Array.isArray(data.HitLines) ? data.HitLines : [];
            if (hits.length === 0) {
                const row = document.createElement('tr');
                const cell = document.createElement('td');
                cell.colSpan = 2;
                cell.style.textAlign = 'center';
                cell.style.color = '#7A8DA0';
                cell.textContent = '没有命中行。';
                row.appendChild(cell);
                body.appendChild(row);
            } else {
                hits.forEach((hit) => {
                    const row = document.createElement('tr');
                    row.append(createCell(String(hit.LineNumber), 'mono'), createCell(hit.Text || '', 'mono'));
                    body.appendChild(row);
                });
            }
        } catch (error) {
            setText('fileDetailPath', error.message || '读取详情失败');
            setText('fileDetailMeta', '—');
        }
    }

    /* ------------------------------------------------------------ devices */

    async function fetchDevices(force = false) {
        if (state.deviceInFlight) {
            return;
        }

        state.deviceInFlight = true;
        try {
            const data = await requestJson(force ? '/api/devices?refresh=1' : '/api/devices');
            state.devices = data;
            renderDevices();
        } catch (error) {
            toast(error.message || '读取设备列表失败', 'error');
        } finally {
            state.deviceInFlight = false;
        }
    }

    function renderDevices() {
        const container = $('deviceList');
        if (!container) {
            return;
        }

        const data = state.devices;
        const allDevices = data && Array.isArray(data.Devices) ? data.Devices : [];
        const filter = state.deviceFilter.toLowerCase();
        const devices = allDevices.filter((device) => {
            if (!filter) {
                return true;
            }

            return [device.Name, device.Class, device.BusPath, device.Status]
                .some((value) => String(value ?? '').toLowerCase().includes(filter));
        });

        setText('deviceUpdated', data && data.RefreshedAt ? `更新于 ${formatDateTime(data.RefreshedAt)}` : '—');
        container.innerHTML = '';

        const rows = state.deviceMode === 'tree'
            ? buildDeviceTreeRows(allDevices, devices)
            : devices.map((device) => ({ device, depth: 0 }));

        if (rows.length === 0) {
            const row = document.createElement('tr');
            const cell = document.createElement('td');
            cell.colSpan = 4;
            cell.style.textAlign = 'center';
            cell.style.color = '#7A8DA0';
            cell.textContent = allDevices.length === 0 ? '当前没有读取到设备。' : '没有匹配的设备。';
            row.appendChild(cell);
            container.appendChild(row);
        } else {
            rows.forEach(({ device, depth, isGroup }) => {
                const row = document.createElement('tr');
                if (isGroup) {
                    row.classList.add('device-group-row');
                }
                const nameCell = document.createElement('td');
                if (depth > 0) {
                    const indent = document.createElement('span');
                    indent.className = 'process-tree-indent';
                    indent.textContent = `${'  '.repeat(depth)}└ `;
                    nameCell.appendChild(indent);
                }
                const name = document.createElement(isGroup ? 'strong' : 'span');
                name.textContent = device.Name || '—';
                name.title = device.Name || '';
                nameCell.appendChild(name);

                row.append(
                    nameCell,
                    createCell(device.Class || '—'),
                    createCell(device.BusPath || '—', 'mono table-path'),
                    createCell(device.Status || '—')
                );
                container.appendChild(row);
            });
        }

        const summary = $('deviceSummary');
        if (summary) {
            const classes = new Set(allDevices.map((device) => device.Class).filter(Boolean));
            summary.innerHTML = `
                <div class="summary-card"><span>设备数量</span><strong>${allDevices.length}</strong><small>当前已连接</small></div>
                <div class="summary-card"><span>设备类别</span><strong>${classes.size}</strong><small>按总线/类别去重</small></div>
                <div class="summary-card"><span>显示模式</span><strong>${state.deviceMode === 'tree' ? '树状' : '列表'}</strong><small>支持名称/类别/路径过滤</small></div>
                <div class="summary-card"><span>最后更新</span><strong>${data && data.RefreshedAt ? formatTime(data.RefreshedAt) : '—'}</strong><small>${data && data.Note ? escapeHtml(data.Note) : '设备清单缓存 1 小时'}</small></div>
            `;
        }

        setText('deviceNote', data && data.Note ? data.Note : `共 ${allDevices.length} 个设备；设备清单每小时异步刷新。`);
    }

    function buildDeviceTreeRows(allDevices, filtered) {
        const hasParentData = allDevices.some((device) => device.ParentBusPath);
        if (!hasParentData) {
            return buildDeviceBusGroups(allDevices, filtered);
        }

        const map = new Map();
        allDevices.forEach((device) => {
            if (device.BusPath) {
                map.set(device.BusPath, device);
            }
        });

        const children = new Map();
        const roots = [];
        allDevices.forEach((device) => {
            const parentPath = findDeviceParentPath(device, map);
            if (parentPath && map.has(parentPath) && parentPath !== device.BusPath) {
                if (!children.has(parentPath)) {
                    children.set(parentPath, []);
                }
                children.get(parentPath).push(device);
            } else {
                roots.push(device);
            }
        });

        const byName = (a, b) => String(a.Name || '').localeCompare(String(b.Name || ''));
        roots.sort(byName);
        children.forEach((list) => list.sort(byName));

        const visible = new Set(filtered.map((device) => device.BusPath));
        const includeAncestors = (device) => {
            let parentPath = findDeviceParentPath(device, map);
            const guard = new Set();
            while (parentPath && map.has(parentPath) && !guard.has(parentPath)) {
                guard.add(parentPath);
                visible.add(parentPath);
                parentPath = findDeviceParentPath(map.get(parentPath), map);
            }
        };
        filtered.forEach(includeAncestors);

        const result = [];
        const visited = new Set();
        const walk = (device, depth) => {
            if (!device.BusPath || visited.has(device.BusPath)) {
                return;
            }
            visited.add(device.BusPath);
            if (visible.has(device.BusPath)) {
                result.push({ device, depth });
            }
            (children.get(device.BusPath) || []).forEach((child) => walk(child, depth + 1));
        };
        roots.forEach((root) => walk(root, 0));
        allDevices.forEach((device) => {
            if (device.BusPath && !visited.has(device.BusPath)) {
                walk(device, 0);
            }
        });

        return result;
    }

    function findDeviceParentPath(device, map) {
        if (device.ParentBusPath && map.has(device.ParentBusPath)) {
            return device.ParentBusPath;
        }

        let path = String(device.BusPath || '');
        while (path.length > 1) {
            const slash = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));
            if (slash <= 0) {
                break;
            }
            path = path.slice(0, slash);
            if (map.has(path)) {
                return path;
            }
        }

        return '';
    }

    function buildDeviceBusGroups(allDevices, filtered) {
        const filteredPaths = new Set(filtered.map((device) => device.BusPath));
        const groups = new Map();
        allDevices.forEach((device) => {
            const groupName = deviceBusGroupName(device.BusPath);
            if (!groups.has(groupName)) {
                groups.set(groupName, []);
            }
            groups.get(groupName).push(device);
        });

        const result = [];
        const groupNames = Array.from(groups.keys()).sort((a, b) => a.localeCompare(b));
        groupNames.forEach((groupName) => {
            const allGroupDevices = groups.get(groupName);
            const groupMatches = groupName.toLowerCase().includes(state.deviceFilter.toLowerCase());
            const children = groupMatches && state.deviceFilter
                ? allGroupDevices
                : allGroupDevices.filter((device) => filteredPaths.has(device.BusPath));
            if (children.length === 0 && !groupMatches) {
                return;
            }

            result.push({
                device: {
                    Name: `${groupName}（${allGroupDevices.length}）`,
                    Class: '总线分组',
                    BusPath: groupName,
                    Status: '分组'
                },
                depth: 0,
                isGroup: true
            });
            children
                .sort((a, b) => String(a.Name || '').localeCompare(String(b.Name || '')))
                .forEach((device) => result.push({ device, depth: 1 }));
        });

        return result;
    }

    function deviceBusGroupName(busPath) {
        const path = String(busPath || '');
        const separator = path.search(/[\\/]/);
        let name = separator > 0 ? path.slice(0, separator) : (path || '其他设备');
        if (/^\{[0-9A-Fa-f-]{20,}\}$/.test(name)) {
            return '软件设备';
        }
        if (name.length > 24) {
            return `${name.slice(0, 20)}…`;
        }
        return name;
    }

    /* ------------------------------------------------------------ disk usage */

    function openUsageModal(rootPath) {
        if (!state.adminMode || !rootPath) {
            return;
        }

        state.usageRoot = rootPath;
        state.usagePath = rootPath;
        openModal('usageModal');
        fetchDiskUsage(rootPath);
    }

    async function fetchDiskUsage(path, force = false) {
        if (state.usageInFlight) {
            return;
        }

        state.usageInFlight = true;
        setText('usageStatus', '正在读取…');
        try {
            const url = `/api/disks/usage?path=${encodeURIComponent(path)}${force ? '&refresh=1' : ''}`;
            const data = await requestJson(url);
            renderDiskUsage(data);
        } catch (error) {
            setText('usageStatus', '读取失败');
            setText('usageNote', error.message || '读取目录占用失败');
            $('usageNote').hidden = false;
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            }
        } finally {
            state.usageInFlight = false;
        }
    }

    function renderDiskUsage(data) {
        state.usagePath = data.Path || state.usagePath;
        setText('usagePath', data.Path || '—');
        setText('usageStatus', data.Status === 'scanning' ? '扫描中…' : data.Status === 'ready' ? '已完成' : '错误');
        setText('usageTotal', data.TotalBytes != null ? `总大小 ${formatBytes(data.TotalBytes)}` : '—');
        const note = $('usageNote');
        if (data.Note) {
            note.textContent = data.Note;
            note.hidden = false;
        } else {
            note.hidden = true;
        }

        const body = $('usageList');
        body.innerHTML = '';
        const entries = Array.isArray(data.Entries) ? data.Entries : [];
        if (entries.length === 0) {
            const row = document.createElement('tr');
            const cell = document.createElement('td');
            cell.colSpan = 5;
            cell.style.textAlign = 'center';
            cell.style.color = '#7A8DA0';
            cell.textContent = data.Status === 'scanning' ? '正在后台扫描，请稍候…' : '没有可显示的条目。';
            row.appendChild(cell);
            body.appendChild(row);
        } else {
            entries.forEach((entry) => {
                const row = document.createElement('tr');
                const nameCell = document.createElement('td');
                if (entry.IsDirectory) {
                    const link = document.createElement('button');
                    link.type = 'button';
                    link.className = 'usage-dir';
                    link.textContent = entry.Name || entry.FullPath;
                    link.addEventListener('click', () => fetchDiskUsage(entry.FullPath));
                    nameCell.appendChild(link);
                } else {
                    nameCell.textContent = entry.Name || '—';
                }
                const typeCell = createCell(entry.IsDirectory ? '目录' : '文件');
                const sizeCell = createCell(formatBytes(entry.SizeBytes), 'mono');
                const countCell = createCell(String(entry.ItemCount || 0), 'mono');
                const actionCell = document.createElement('td');
                actionCell.className = 'align-right';
                if (entry.IsDirectory) {
                    const open = document.createElement('button');
                    open.type = 'button';
                    open.className = 'btn-mini';
                    open.textContent = '分析';
                    open.addEventListener('click', () => fetchDiskUsage(entry.FullPath));
                    actionCell.appendChild(open);
                } else {
                    actionCell.textContent = '—';
                }
                row.append(nameCell, typeCell, sizeCell, countCell, actionCell);
                body.appendChild(row);
            });
        }

        const up = $('usageUp');
        if (up) {
            up.disabled = !state.usageRoot || state.usagePath === state.usageRoot;
        }

        if (state.usageTimer) {
            window.clearTimeout(state.usageTimer);
            state.usageTimer = null;
        }
        if (data.Status === 'scanning') {
            state.usageTimer = window.setTimeout(() => {
                if (!$('usageModal').hidden) {
                    fetchDiskUsage(state.usagePath);
                }
            }, 1500);
        }
    }

    function closeUsageModal() {
        if (state.usageTimer) {
            window.clearTimeout(state.usageTimer);
            state.usageTimer = null;
        }
        state.usagePath = '';
        state.usageRoot = '';
        closeModal('usageModal');
    }

    function usageParentPath(path) {
        const sPath = String(path || '').replace(/[\\/]+$/, '');
        const iSlash = Math.max(sPath.lastIndexOf('/'), sPath.lastIndexOf('\\'));
        if (iSlash <= 0) {
            return state.usageRoot || sPath;
        }
        const sParent = sPath.slice(0, iSlash);
        return sParent.length < state.usageRoot.length ? state.usageRoot : sParent;
    }

    function createCell(text, className) {
        const cell = document.createElement('td');
        if (className) {
            cell.className = className;
        }
        cell.textContent = text ?? '—';
        return cell;
    }

    /* ------------------------------------------------------------ file manager */

    async function fetchFileManager(path = '') {
        if (state.fileManagerInFlight) {
            return;
        }

        state.fileManagerInFlight = true;
        try {
            const target = path || state.fileManagerPath || '';
            if (target && state.fileManagerPath && target !== state.fileManagerPath) {
                state.fileSelected.clear();
            }
            const data = await requestJson(`/api/files${target ? `?path=${encodeURIComponent(target)}` : ''}`);
            state.fileManager = data;
            state.fileManagerPath = data.Path || target;
            renderFileManager();
        } catch (error) {
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            } else {
                toast(error.message || '读取文件列表失败', 'error');
            }
        } finally {
            state.fileManagerInFlight = false;
        }
    }

    function renderFileManager() {
        const container = $('fileManagerList');
        if (!container) {
            return;
        }

        const data = state.fileManager;
        const entries = data && Array.isArray(data.Entries) ? data.Entries : [];
        if (data) {
            state.fileManagerPath = data.Path || state.fileManagerPath;
            state.fileManagerRoots = data.Roots || [];
        }

        const pathInput = $('filePathInput');
        if (pathInput) {
            pathInput.value = state.fileManagerPath || '';
        }

        const rootsSelect = $('fileRoots');
        if (rootsSelect) {
            const roots = state.fileManagerRoots || [];
            const currentRoot = roots.find((root) => String(state.fileManagerPath).startsWith(root)) || roots[0] || '';
            rootsSelect.innerHTML = '';
            roots.forEach((root) => {
                const option = document.createElement('option');
                option.value = root;
                option.textContent = root;
                rootsSelect.appendChild(option);
            });
            if (currentRoot) {
                rootsSelect.value = currentRoot;
            }
        }

        container.innerHTML = '';
        if (entries.length === 0) {
            const row = document.createElement('tr');
            const cell = document.createElement('td');
            cell.colSpan = 9;
            cell.style.textAlign = 'center';
            cell.style.color = '#7A8DA0';
            cell.textContent = data ? '目录为空或无法访问。' : '尚未读取文件列表。';
            row.appendChild(cell);
            container.appendChild(row);
        } else {
            entries.forEach((entry) => {
                const row = document.createElement('tr');
                const checkCell = document.createElement('td');
                checkCell.className = 'check-cell';
                const checkbox = document.createElement('input');
                checkbox.type = 'checkbox';
                checkbox.checked = state.fileSelected.has(entry.FullPath);
                checkbox.dataset.path = entry.FullPath;
                checkbox.setAttribute('aria-label', `选择 ${entry.Name}`);
                checkbox.addEventListener('change', () => {
                    if (checkbox.checked) {
                        state.fileSelected.add(entry.FullPath);
                    } else {
                        state.fileSelected.delete(entry.FullPath);
                    }
                    updateFileSelection(entries);
                });
                checkCell.appendChild(checkbox);
                const nameCell = document.createElement('td');
                const name = document.createElement(entry.IsDirectory ? 'button' : 'span');
                name.textContent = entry.Name || '—';
                if (entry.IsDirectory) {
                    name.type = 'button';
                    name.className = 'file-dir-link';
                    name.addEventListener('click', () => fetchFileManager(entry.FullPath));
                }
                nameCell.appendChild(name);
                const typeCell = createCell(entry.IsDirectory ? '目录' : '文件');
                const sizeCell = createCell(entry.IsDirectory ? '—' : formatBytes(entry.SizeBytes), 'mono');
                const modifiedCell = createCell(entry.ModifiedAt ? formatFileDateTime(entry.ModifiedAt) : '—');
                const ownerCell = createCell(entry.Owner || '—');
                const groupCell = createCell(entry.Group || '—');
                const modeCell = createCell(entry.Mode || '—', 'mono');

                const actions = document.createElement('td');
                actions.className = 'align-right';
                const actionBox = document.createElement('span');
                actionBox.className = 'table-actions';
                if (!entry.IsDirectory) {
                    const download = document.createElement('a');
                    download.className = 'btn-mini';
                    download.textContent = '下载';
                    download.href = `/api/files/download?path=${encodeURIComponent(entry.FullPath)}`;
                    download.setAttribute('download', '');
                    actionBox.appendChild(download);

                    if (isArchiveFile(entry.Name)) {
                        const extract = document.createElement('button');
                        extract.type = 'button';
                        extract.className = 'btn-mini';
                        extract.textContent = '解包';
                        extract.addEventListener('click', () => {
                            state.fileSelected.clear();
                            state.fileSelected.add(entry.FullPath);
                            updateFileSelection(entries);
                            openFileOperationModal('extract');
                        });
                        actionBox.appendChild(extract);
                    }
                }
                if (data && data.IsLinux) {
                    const permissionButton = document.createElement('button');
                    permissionButton.type = 'button';
                    permissionButton.className = 'btn-mini';
                    permissionButton.textContent = '权限';
                    permissionButton.addEventListener('click', () => openFilePermission(entry));
                    actionBox.appendChild(permissionButton);
                }
                const deleteButton = document.createElement('button');
                deleteButton.type = 'button';
                deleteButton.className = 'btn-mini danger';
                deleteButton.textContent = '删除';
                deleteButton.addEventListener('click', () => deleteFileEntry(entry));
                actionBox.appendChild(deleteButton);
                actions.appendChild(actionBox);
                row.append(checkCell, nameCell, typeCell, sizeCell, modifiedCell, ownerCell, groupCell, modeCell, actions);
                container.appendChild(row);
            });
        }

        updateFileSelection(entries);

        const summary = $('fileManagerSummary');
        if (summary) {
            const dirs = entries.filter((entry) => entry.IsDirectory).length;
            const files = entries.length - dirs;
            summary.innerHTML = `
                <div class="summary-card"><span>当前目录</span><strong class="summary-path" title="${escapeHtml(data?.Path || '—')}">${escapeHtml(data?.Path || '—')}</strong><small>${data?.ParentPath ? '可返回上一级' : '根目录'}</small></div>
                <div class="summary-card"><span>条目</span><strong>${entries.length}</strong><small>${dirs} 目录 / ${files} 文件</small></div>
                <div class="summary-card"><span>所有者/权限</span><strong>${data?.IsLinux ? 'Linux' : 'Windows'}</strong><small>${data?.IsLinux ? '可修改 chown/chmod' : '仅显示文件信息'}</small></div>
                <div class="summary-card"><span>最后刷新</span><strong>${data?.RefreshedAt ? formatTime(data.RefreshedAt) : '—'}</strong><small>最多显示 2000 项</small></div>
            `;
        }

        const up = $('fileUp');
        if (up) {
            up.disabled = !data || !data.ParentPath;
        }
        setText('fileManagerNote', data?.Note || (data ? `当前目录：${data.Path}` : '—'));
    }

    function isArchiveFile(name) {
        const value = String(name || '').toLowerCase();
        return value.endsWith('.zip') || value.endsWith('.tar') || value.endsWith('.tar.gz') || value.endsWith('.tgz');
    }

    function updateFileSelection(entries = null) {
        const selection = state.fileSelected;
        const extractable = selection.size === 1 && isArchiveFile(Array.from(selection)[0]);
        setText('fileSelectionInfo', selection.size > 0 ? `已选择 ${selection.size} 项` : '未选择');
        [$('fileMove'), $('fileCopy'), $('fileArchive'), $('fileDeleteSelected')].forEach((button) => {
            if (button) {
                button.disabled = selection.size === 0;
            }
        });
        if ($('fileExtract')) {
            $('fileExtract').disabled = !extractable;
        }
        const selectAll = $('fileSelectAll');
        if (selectAll && entries) {
            selectAll.checked = entries.length > 0 && entries.every((entry) => selection.has(entry.FullPath));
        }
    }

    function openFileMkdirModal() {
        if (!state.adminMode || !state.fileManagerPath) {
            return;
        }

        $('fileMkdirParent').value = state.fileManagerPath;
        $('fileMkdirName').value = '';
        openModal('fileMkdirModal');
    }

    async function submitFileMkdir() {
        const name = $('fileMkdirName').value.trim();
        if (!name) {
            toast('请输入目录名称', 'warning');
            return;
        }

        const button = $('fileMkdirSubmit');
        button.disabled = true;
        try {
            const result = await requestJson('/api/files/mkdir', {
                method: 'POST',
                body: JSON.stringify({ ParentPath: $('fileMkdirParent').value, Name: name })
            });
            toast(result.Message || '目录已创建', 'success');
            closeModal('fileMkdirModal');
            fetchFileManager(state.fileManagerPath);
        } catch (error) {
            toast(error.message || '创建目录失败', 'error');
        } finally {
            button.disabled = false;
        }
    }

    function openFileOperationModal(mode, pathsOverride = null) {
        if (!state.adminMode) {
            return;
        }

        const paths = pathsOverride || Array.from(state.fileSelected);
        if (paths.length === 0) {
            toast('请先选择文件或目录', 'warning');
            return;
        }

        state.fileOperationMode = mode;
        state.fileOperationPaths = paths;
        const titles = { copy: '复制所选项目', move: '移动所选项目', archive: '打包所选项目', extract: '解包压缩文件' };
        setText('fileOperationTitle', titles[mode] || '文件操作');
        const names = paths.map((path) => path.split(/[\\/]/).pop()).join('、');
        setText('fileOperationSummary', `${paths.length} 项：${names}`);
        $('fileOperationDestination').value = state.fileManagerPath || '';
        $('fileArchiveFields').hidden = mode !== 'archive';
        $('fileOperationOverwrite').checked = false;
        const archiveName = $('fileArchiveName');
        const format = $('fileArchiveFormat');
        format.value = 'zip';
        archiveName.value = `archive-${new Date().toISOString().replace(/[-:TZ.]/g, '').slice(0, 14)}.zip`;
        $('fileOperationHint').textContent = mode === 'extract'
            ? '压缩包会先解包到临时目录，成功后再移动到目标目录；可在任务队列查看进度或取消。'
            : '操作会进入后台任务队列，可关闭页面后继续执行；任务入队后不再依赖当前管理员会话。';
        openModal('fileOperationModal');
    }

    async function submitFileOperation() {
        const mode = state.fileOperationMode;
        const paths = state.fileOperationPaths;
        if (!mode || paths.length === 0) {
            return;
        }

        const destination = $('fileOperationDestination').value.trim();
        if (!destination) {
            toast('请输入目标目录', 'warning');
            return;
        }

        const button = $('fileOperationSubmit');
        button.disabled = true;
        try {
            let endpoint = `/api/files/${mode}`;
            let body;
            if (mode === 'extract') {
                body = { Path: paths[0], DestinationPath: destination, Overwrite: $('fileOperationOverwrite').checked };
            } else if (mode === 'archive') {
                body = {
                    Paths: paths,
                    DestinationPath: destination,
                    ArchiveName: $('fileArchiveName').value.trim(),
                    Format: $('fileArchiveFormat').value,
                    Overwrite: $('fileOperationOverwrite').checked
                };
            } else {
                body = { Paths: paths, DestinationPath: destination, Overwrite: $('fileOperationOverwrite').checked };
            }

            const result = await requestJson(endpoint, { method: 'POST', body: JSON.stringify(body) });
            toast(`${result.Message || '已加入任务队列'}（任务 ${String(result.Detail || '').slice(0, 8)}）`, 'success');
            closeModal('fileOperationModal');
            state.fileSelected.clear();
            updateFileSelection();
        } catch (error) {
            toast(error.message || '加入任务队列失败', 'error');
        } finally {
            button.disabled = false;
        }
    }

    async function deleteSelectedFiles() {
        const paths = Array.from(state.fileSelected);
        if (paths.length === 0 || !window.confirm(`确定删除选中的 ${paths.length} 项吗？\n目录会连同全部内容一起删除，且不可恢复。`)) {
            return;
        }

        for (const path of paths) {
            try {
                await requestJson('/api/files/delete', {
                    method: 'POST',
                    body: JSON.stringify({ Path: path, Recursive: true })
                });
            } catch (error) {
                toast(error.message || `删除失败：${path}`, 'error');
                break;
            }
        }
        state.fileSelected.clear();
        fetchFileManager(state.fileManagerPath);
    }

    function openFileUploadModal() {
        if (!state.adminMode || !state.fileManagerPath) {
            return;
        }

        state.fileUploadTarget = state.fileManagerPath;
        $('fileUploadPath').value = state.fileUploadTarget;
        $('fileUploadFile').value = '';
        $('fileUploadOverwrite').checked = false;
        updateFileUploadLimitHint();
        openModal('fileUploadModal');
    }

    function updateFileUploadLimitHint() {
        const hint = $('fileUploadLimitHint');
        if (!hint) {
            return;
        }

        const limit = Number(state.overview?.Config?.FileUploadSizeLimitGB ?? 0);
        hint.textContent = limit > 0
            ? `单文件最大 ${limit} GB；上传先写临时文件，成功后再替换目标文件。`
            : '单文件大小不限；上传先写临时文件，成功后再替换目标文件。';
    }

    async function submitFileUpload() {
        const fileInput = $('fileUploadFile');
        const files = Array.from(fileInput?.files || []);
        if (files.length === 0) {
            toast('请选择要上传的文件', 'warning');
            return;
        }

        const button = $('fileUploadSubmit');
        button.disabled = true;
        button.textContent = '加入队列…';
        const form = new FormData();
        form.append('path', state.fileUploadTarget || state.fileManagerPath);
        form.append('overwrite', $('fileUploadOverwrite').checked ? '1' : '0');
        files.forEach((file) => form.append('file', file));
        try {
            const result = await requestJson('/api/files/upload', { method: 'POST', body: form });
            toast(result.Message || '已加入上传任务队列', 'success');
            closeModal('fileUploadModal');
            fetchFileManager(state.fileManagerPath);
        } catch (error) {
            toast(error.message || '上传失败', 'error');
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            }
        } finally {
            button.disabled = false;
            button.textContent = '上传';
        }
    }

    function openFilePermission(entry) {
        if (!state.adminMode || !entry) {
            return;
        }

        state.filePermissionTarget = entry.FullPath;
        $('filePermissionPath').textContent = entry.FullPath;
        $('fileOwner').value = entry.Owner || '';
        $('fileGroup').value = entry.Group || '';
        $('fileMode').value = entry.Mode || '';
        $('fileRecursive').checked = Boolean(entry.IsDirectory);
        openModal('filePermissionModal');
    }

    async function submitFilePermission() {
        if (!state.filePermissionTarget) {
            return;
        }

        const button = $('filePermissionSubmit');
        button.disabled = true;
        try {
            const result = await requestJson('/api/files/permissions', {
                method: 'POST',
                body: JSON.stringify({
                    Path: state.filePermissionTarget,
                    Owner: $('fileOwner').value.trim(),
                    Group: $('fileGroup').value.trim(),
                    Mode: $('fileMode').value.trim(),
                    Recursive: $('fileRecursive').checked
                })
            });
            toast(result.Message || '已更新', 'success');
            closeModal('filePermissionModal');
            fetchFileManager(state.fileManagerPath);
        } catch (error) {
            toast(error.message || '修改权限失败', 'error');
        } finally {
            button.disabled = false;
        }
    }

    async function deleteFileEntry(entry) {
        if (!entry) {
            return;
        }

        const isDirectory = Boolean(entry.IsDirectory);
        const message = isDirectory
            ? `确定删除目录“${entry.Name}”及其全部内容吗？\n该操作不可恢复。`
            : `确定删除文件“${entry.Name}”吗？`;
        if (!window.confirm(message)) {
            return;
        }

        try {
            const result = await requestJson('/api/files/delete', {
                method: 'POST',
                body: JSON.stringify({ Path: entry.FullPath, Recursive: isDirectory })
            });
            toast(result.Message || '已删除', 'success');
            fetchFileManager(state.fileManagerPath);
        } catch (error) {
            toast(error.message || '删除失败', 'error');
        }
    }

    /* ------------------------------------------------------------ users & groups */

    async function fetchUserManagement() {
        if (state.userManagementInFlight) {
            return;
        }

        state.userManagementInFlight = true;
        try {
            state.userManagement = await requestJson('/api/users');
            renderUserManagement();
        } catch (error) {
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            } else {
                toast(error.message || '读取用户列表失败', 'error');
            }
        } finally {
            state.userManagementInFlight = false;
        }
    }

    function renderUserManagement() {
        const data = state.userManagement;
        const users = data && Array.isArray(data.Users) ? data.Users : [];
        const groups = data && Array.isArray(data.Groups) ? data.Groups : [];
        const filter = state.userFilter.toLowerCase();
        const isLinux = Boolean(data && data.IsLinux);
        const head = $('userTableHead');
        const body = $('userList');
        if (!head || !body) {
            return;
        }

        const filteredUsers = users.filter((user) => {
            if (!filter) {
                return true;
            }
            return [user.Name, user.FullName, user.HomePath, ...(user.Groups || [])]
                .some((value) => String(value ?? '').toLowerCase().includes(filter));
        });
        const filteredGroups = groups.filter((group) => {
            if (!filter) {
                return true;
            }
            return [group.Name, ...(group.Members || [])]
                .some((value) => String(value ?? '').toLowerCase().includes(filter));
        });

        const createButton = $('userCreate');
        if (createButton) {
            createButton.textContent = state.userViewMode === 'groups' ? '新增用户组' : '新增用户';
        }

        head.innerHTML = '';
        const headRow = document.createElement('tr');
        const headers = state.userViewMode === 'groups'
            ? ['组名', 'GID', '成员', '类型', '操作']
            : ['用户名', '全名', '隶属组', '用户目录', '上次登录', 'sudo', '操作'];
        headers.forEach((text, index) => {
            const th = document.createElement('th');
            th.textContent = text;
            if (index === headers.length - 1) {
                th.className = 'align-right';
            }
            headRow.appendChild(th);
        });
        head.appendChild(headRow);

        body.innerHTML = '';
        if (state.userViewMode === 'groups') {
            if (filteredGroups.length === 0) {
                addEmptyTableRow(body, 5, '没有匹配的用户组。');
            } else {
                filteredGroups.forEach((group) => {
                    const row = document.createElement('tr');
                    const nameCell = createCell(group.Name || '—');
                    const gidCell = createCell(group.Gid || '—', 'mono');
                    const memberCell = createCell((group.Members || []).join(', ') || '—');
                    const typeCell = createCell(group.IsSystem ? '系统组' : '普通组');
                    const actionCell = document.createElement('td');
                    actionCell.className = 'align-right';
                    const actions = document.createElement('span');
                    actions.className = 'table-actions';
                    if (!group.IsSystem) {
                        const edit = document.createElement('button');
                        edit.type = 'button';
                        edit.className = 'btn-mini';
                        edit.textContent = '编辑';
                        edit.addEventListener('click', () => openGroupModal(group));
                        actions.appendChild(edit);

                        const del = document.createElement('button');
                        del.type = 'button';
                        del.className = 'btn-mini danger';
                        del.textContent = '删除';
                        del.addEventListener('click', () => deleteGroup(group));
                        actions.appendChild(del);
                    } else {
                        actions.textContent = '—';
                    }
                    actionCell.appendChild(actions);
                    row.append(nameCell, gidCell, memberCell, typeCell, actionCell);
                    body.appendChild(row);
                });
            }
        } else if (filteredUsers.length === 0) {
            addEmptyTableRow(body, 7, '没有匹配的用户。');
        } else {
            filteredUsers.forEach((user) => {
                const row = document.createElement('tr');
                const nameCell = createCell(user.Name || '—');
                const fullCell = createCell(user.FullName || '—');
                const groupsCell = createCell((user.Groups || []).join(', ') || '—');
                const homeCell = createCell(user.HomePath || '—', 'mono table-path');
                const lastCell = createCell(user.LastLogin || '—');
                const sudoCell = createCell(user.IsSudo ? '是' : '否');
                const actionCell = document.createElement('td');
                actionCell.className = 'align-right';
                const actions = document.createElement('span');
                actions.className = 'table-actions';
                if (!user.IsSystem) {
                    const edit = document.createElement('button');
                    edit.type = 'button';
                    edit.className = 'btn-mini';
                    edit.textContent = '编辑';
                    edit.addEventListener('click', () => openUserModal(user));
                    actions.appendChild(edit);
                    const del = document.createElement('button');
                    del.type = 'button';
                    del.className = 'btn-mini danger';
                    del.textContent = '删除';
                    del.addEventListener('click', () => openUserDeleteModal(user));
                    actions.appendChild(del);
                } else {
                    actions.textContent = '—';
                }
                actionCell.appendChild(actions);
                row.append(nameCell, fullCell, groupsCell, homeCell, lastCell, sudoCell, actionCell);
                body.appendChild(row);
            });
        }

        const summary = $('userSummary');
        if (summary) {
            const sudoCount = users.filter((user) => user.IsSudo).length;
            summary.innerHTML = `
                <div class="summary-card"><span>用户</span><strong>${users.length}</strong><small>本机账户</small></div>
                <div class="summary-card"><span>用户组</span><strong>${groups.length}</strong><small>本机用户组</small></div>
                <div class="summary-card"><span>sudo 用户</span><strong>${isLinux ? sudoCount : '—'}</strong><small>${isLinux ? (data?.SudoGroup || 'sudo') + ' 组' : 'Windows 不适用'}</small></div>
                <div class="summary-card"><span>最后刷新</span><strong>${data?.RefreshedAt ? formatTime(data.RefreshedAt) : '—'}</strong><small>${data?.IsLinux ? 'Linux' : 'Windows'}</small></div>
            `;
        }

        setText('userNote', data?.Note || '—');
    }

    function addEmptyTableRow(body, colSpan, text) {
        const row = document.createElement('tr');
        const cell = document.createElement('td');
        cell.colSpan = colSpan;
        cell.style.textAlign = 'center';
        cell.style.color = '#7A8DA0';
        cell.textContent = text;
        row.appendChild(cell);
        body.appendChild(row);
    }

    function openUserModal(user = null) {
        if (!state.adminMode) {
            return;
        }

        const data = state.userManagement;
        const isLinux = Boolean(data && data.IsLinux);
        state.editingUserName = user?.Name || '';
        setText('userModalTitle', user ? `编辑用户：${user.Name}` : '新增用户');
        $('userName').value = user?.Name || '';
        $('userName').readOnly = false;
        $('userPassword').value = '';
        $('userPasswordConfirm').value = '';
        $('userHome').value = user?.HomePath || '';
        $('userHomeField').hidden = !isLinux;
        $('userSudoField').hidden = !isLinux;
        $('userAllowSudo').checked = Boolean(user?.IsSudo);
        $('userHome').placeholder = isLinux ? '/home/username 或 /media/dataX/newuser' : '';

        const selected = new Set((user?.Groups || []).map((group) => String(group)));
        if (!user && !isLinux) {
            selected.add('Users');
        }
        const list = $('userGroupsList');
        list.innerHTML = '';
        (data?.Groups || []).forEach((group) => {
            const label = document.createElement('label');
            label.className = 'check-line check-line-compact';
            const checkbox = document.createElement('input');
            checkbox.type = 'checkbox';
            checkbox.value = group.Name;
            checkbox.checked = selected.has(group.Name);
            if (isLinux && group.Name === state.editingUserName) {
                checkbox.checked = true;
                checkbox.disabled = true;
            }
            label.append(checkbox, document.createTextNode(group.Name));
            list.appendChild(label);
        });

        openModal('userModal');
    }

    async function submitUserModal() {
        const userName = $('userName').value.trim();
        const isEdit = Boolean(state.editingUserName);
        const isLinux = Boolean(state.userManagement?.IsLinux);
        const groups = $$('#userGroupsList input[type="checkbox"]')
            .filter((checkbox) => checkbox.checked)
            .map((checkbox) => checkbox.value);
        const body = {
            UserName: userName,
            Password: $('userPassword').value,
            ConfirmPassword: $('userPasswordConfirm').value,
            Groups: groups,
            HomePath: isLinux ? $('userHome').value.trim() : '',
            AllowSudo: isLinux && $('userAllowSudo').checked
        };

        if (!userName) {
            toast('请输入用户名', 'warning');
            return;
        }

        if (!isEdit && !body.Password) {
            toast('请输入密码', 'warning');
            return;
        }

        if (body.Password && body.Password !== body.ConfirmPassword) {
            toast('两次输入的密码不一致', 'warning');
            return;
        }

        const button = $('userModalSubmit');
        button.disabled = true;
        try {
            const url = isEdit ? `/api/users/${encodeURIComponent(state.editingUserName)}` : '/api/users';
            const result = await requestJson(url, {
                method: isEdit ? 'PUT' : 'POST',
                body: JSON.stringify(body)
            });
            toast(result.Message || '保存成功', 'success');
            closeModal('userModal');
            fetchUserManagement();
        } catch (error) {
            toast(error.message || '保存用户失败', 'error');
        } finally {
            button.disabled = false;
        }
    }

    function openGroupModal(group = null) {
        if (!state.adminMode) {
            return;
        }

        state.editingGroupName = group?.Name || '';
        setText('groupModalTitle', group ? `编辑用户组：${group.Name}` : '新增用户组');
        $('groupName').value = group?.Name || '';
        $('groupName').readOnly = Boolean(group);
        $('groupNewNameField').hidden = !group;
        $('groupNewName').value = group?.Name || '';
        const selected = new Set((group?.Members || []).map((member) => String(member)));
        const list = $('groupMembersList');
        list.innerHTML = '';
        (state.userManagement?.Users || []).forEach((user) => {
            const label = document.createElement('label');
            label.className = 'check-line check-line-compact';
            const checkbox = document.createElement('input');
            checkbox.type = 'checkbox';
            checkbox.value = user.Name;
            checkbox.checked = selected.has(user.Name);
            label.append(checkbox, document.createTextNode(user.Name));
            list.appendChild(label);
        });
        openModal('groupModal');
    }

    async function submitGroupModal() {
        const isEdit = Boolean(state.editingGroupName);
        const groupName = $('groupName').value.trim();
        const newName = isEdit ? $('groupNewName').value.trim() : groupName;
        const members = $$('#groupMembersList input[type="checkbox"]')
            .filter((checkbox) => checkbox.checked)
            .map((checkbox) => checkbox.value);
        if (!groupName) {
            toast('请输入组名', 'warning');
            return;
        }

        const button = $('groupModalSubmit');
        button.disabled = true;
        try {
            const url = isEdit ? `/api/groups/${encodeURIComponent(state.editingGroupName)}` : '/api/groups';
            const result = await requestJson(url, {
                method: isEdit ? 'PUT' : 'POST',
                body: JSON.stringify({ GroupName: groupName, NewName: newName, Members: members })
            });
            toast(result.Message || '保存成功', 'success');
            closeModal('groupModal');
            fetchUserManagement();
        } catch (error) {
            toast(error.message || '保存用户组失败', 'error');
        } finally {
            button.disabled = false;
        }
    }

    function openUserDeleteModal(user) {
        if (!user || !state.adminMode) {
            return;
        }

        state.deletingUser = user;
        setText('userDeleteTitle', `删除用户：${user.Name}`);
        setText('userDeletePath', user.HomePath || '用户目录未知');
        $('userDeleteHome').checked = false;
        openModal('userDeleteModal');
    }

    async function submitUserDelete() {
        const user = state.deletingUser;
        if (!user) {
            return;
        }

        const button = $('userDeleteSubmit');
        button.disabled = true;
        try {
            const url = `/api/users/${encodeURIComponent(user.Name)}${$('userDeleteHome').checked ? '?removeHome=1' : ''}`;
            const result = await requestJson(url, { method: 'DELETE' });
            toast(result.Message || '已删除用户', 'success');
            closeModal('userDeleteModal');
            state.deletingUser = null;
            fetchUserManagement();
        } catch (error) {
            toast(error.message || '删除用户失败', 'error');
        } finally {
            button.disabled = false;
        }
    }

    async function deleteGroup(group) {
        if (!group || !window.confirm(`确定删除用户组“${group.Name}”吗？`)) {
            return;
        }

        try {
            const result = await requestJson(`/api/groups/${encodeURIComponent(group.Name)}`, { method: 'DELETE' });
            toast(result.Message || '已删除用户组', 'success');
            fetchUserManagement();
        } catch (error) {
            toast(error.message || '删除用户组失败', 'error');
        }
    }

    /* ------------------------------------------------------------ tools */

    /* ------------------------------------------------------------ web terminal */

    function terminalStatus(text, online) {
        setText('terminalStatus', text);
        setText('terminalStatusChip', online ? '已连接' : '未连接');
        const connection = document.querySelector('.terminal-connection');
        if (connection) {
            connection.classList.toggle('is-online', Boolean(online));
        }
    }

    function updateTerminalPrompt() {
        const prompt = $('terminalPrompt');
        if (prompt) {
            prompt.textContent = state.terminalCwd ? `${state.terminalCwd} $` : '$';
            prompt.title = state.terminalCwd || '';
        }
    }

    function terminalPromptText() {
        return state.terminalCwd ? `${state.terminalCwd} $` : '$';
    }

    function appendTerminal(text) {
        const output = $('terminalOutput');
        if (!output) {
            return;
        }

        const clean = String(text || '')
            .replace(/\x1B\[[0-?]*[ -/]*[@-~]/g, '')
            .replace(/\r/g, '');
        output.textContent += clean;
        if (!clean.endsWith('\n')) {
            output.textContent += '\n';
        }
        output.scrollTop = output.scrollHeight;
    }

    function closeTerminal() {
        const socket = state.terminalSocket;
        state.terminalSocket = null;
        state.terminalConnected = false;
        if (socket && (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CONNECTING)) {
            try {
                socket.close();
            } catch {
                // ignored
            }
        }
        terminalStatus('未连接', false);
    }

    function connectTerminal() {
        if (!state.adminMode) {
            return;
        }

        closeTerminal();
        state.terminalCwd = '';
        updateTerminalPrompt();
        const output = $('terminalOutput');
        if (output && !output.textContent) {
            output.textContent = '正在连接宿主机命令行…\n';
        } else if (output) {
            output.textContent += '正在重新连接…\n';
        }
        const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
        const socket = new WebSocket(`${protocol}//${window.location.host}/ws/terminal`);
        state.terminalSocket = socket;
        terminalStatus('正在连接…', false);

        socket.addEventListener('open', () => {
            state.terminalConnected = true;
            terminalStatus('已连接', true);
            $('terminalInput')?.focus();
        });
        socket.addEventListener('message', (event) => {
            const text = String(event.data || '');
            if (text.startsWith('\x01CWD:') && text.endsWith('\x02')) {
                state.terminalCwd = text.slice(5, -1);
                updateTerminalPrompt();
                return;
            }
            appendTerminal(text);
        });
        socket.addEventListener('error', () => {
            appendTerminal('[连接错误] 无法建立终端连接。');
            terminalStatus('连接错误', false);
        });
        socket.addEventListener('close', (event) => {
            state.terminalConnected = false;
            if (state.terminalSocket === socket) {
                state.terminalSocket = null;
            }
            terminalStatus('已断开', false);
            if (event.code === 1008) {
                appendTerminal('[已断开] 管理员会话已失效，请重新登录。');
            } else {
                appendTerminal('[连接已关闭]');
            }
        });
    }

    function sendTerminalCommand() {
        const input = $('terminalInput');
        const command = input ? input.value : '';
        if (!state.terminalConnected || !state.terminalSocket) {
            toast('终端尚未连接', 'warning');
            return;
        }

        state.terminalHistory.push(command);
        state.terminalHistoryIndex = state.terminalHistory.length;
        appendTerminal(`${terminalPromptText()} ${command}`);
        state.terminalSocket.send(command + '\n');
        if (input) {
            input.value = '';
            input.focus();
        }
    }

    /* ------------------------------------------------------------ task queue */

    function stopTaskPolling() {
        if (state.taskTimer) {
            window.clearInterval(state.taskTimer);
            state.taskTimer = null;
        }
    }

    function startTaskPolling() {
        stopTaskPolling();
        state.taskTimer = window.setInterval(() => {
            if (state.page === 'tasks' && state.adminMode) {
                fetchTasks();
            }
        }, 2000);
    }

    async function fetchTasks() {
        if (state.taskInFlight || !state.adminMode) {
            return;
        }

        state.taskInFlight = true;
        try {
            state.tasks = await requestJson('/api/tasks');
            renderTasks();
        } catch (error) {
            if (error.status === 403) {
                applyAdminMode(false);
                fetchOverview();
            } else if (state.page === 'tasks') {
                toast(error.message || '读取任务队列失败', 'error');
            }
        } finally {
            state.taskInFlight = false;
        }
    }

    function renderTasks() {
        const data = state.tasks;
        const tasks = data && Array.isArray(data.Tasks) ? data.Tasks : [];
        setText('tasksUpdated', data?.RefreshedAt ? `更新于 ${formatDateTime(data.RefreshedAt)}` : '—');
        const summary = $('taskSummary');
        if (summary) {
            const running = tasks.filter((task) => task.Status === 'running' || task.Status === 'cancelling').length;
            const queued = tasks.filter((task) => task.Status === 'queued').length;
            const completed = tasks.filter((task) => task.Status === 'completed').length;
            const failed = tasks.filter((task) => task.Status === 'failed').length;
            summary.innerHTML = `
                <div class="summary-card"><span>运行中</span><strong>${running}</strong><small>最多并发 2 个</small></div>
                <div class="summary-card"><span>排队</span><strong>${queued}</strong><small>等待执行</small></div>
                <div class="summary-card"><span>已完成</span><strong>${completed}</strong><small>可清除</small></div>
                <div class="summary-card"><span>失败</span><strong>${failed}</strong><small>查看消息</small></div>
            `;
        }

        const body = $('taskList');
        if (!body) {
            return;
        }

        body.innerHTML = '';
        if (tasks.length === 0) {
            addEmptyTableRow(body, 6, '当前没有任务。文件上传、复制、移动、打包和解包会自动进入队列。');
            return;
        }

        tasks.forEach((task) => {
            const row = document.createElement('tr');
            const titleCell = document.createElement('td');
            const title = document.createElement('strong');
            title.textContent = task.Title || task.Kind || '文件任务';
            titleCell.append(title, document.createElement('div'), document.createElement('span'));
            titleCell.lastElementChild.className = 'task-id';
            titleCell.lastElementChild.textContent = `${task.Kind || ''} · ${String(task.Id || '').slice(0, 8)}`;

            const statusCell = document.createElement('td');
            const pill = document.createElement('span');
            pill.className = `status-pill task-status-${escapeHtml(task.Status || 'queued')}`;
            const labels = {
                queued: '排队中',
                running: '执行中',
                cancelling: '取消中',
                completed: '已完成',
                failed: '失败',
                cancelled: '已取消'
            };
            pill.textContent = labels[task.Status] || task.Status || '—';
            statusCell.appendChild(pill);

            const progressCell = document.createElement('td');
            const progressBox = document.createElement('div');
            progressBox.className = 'task-progress';
            const bar = document.createElement('div');
            bar.className = 'task-progress-bar';
            const fill = document.createElement('i');
            fill.style.width = `${Math.max(0, Math.min(100, Number(task.Progress) || 0))}%`;
            bar.appendChild(fill);
            const percent = document.createElement('span');
            percent.textContent = `${Math.round(Number(task.Progress) || 0)}%`;
            progressBox.append(bar, percent);
            progressCell.appendChild(progressBox);

            const amountCell = createCell(
                task.BytesTotal > 0
                    ? `${formatBytes(task.BytesDone)} / ${formatBytes(task.BytesTotal)}`
                    : (task.ItemsTotal > 0 ? `${task.ItemsDone || 0} / ${task.ItemsTotal} 项` : '—'),
                'mono');

            const messageCell = createCell(task.Message || '—');
            const actionCell = document.createElement('td');
            actionCell.className = 'align-right';
            const actions = document.createElement('div');
            actions.className = 'task-actions';
            if (task.CanCancel) {
                const cancel = document.createElement('button');
                cancel.type = 'button';
                cancel.className = 'btn-mini danger';
                cancel.textContent = '取消';
                cancel.addEventListener('click', () => cancelTask(task));
                actions.appendChild(cancel);
            } else {
                actions.textContent = '—';
            }
            actionCell.appendChild(actions);
            row.append(titleCell, statusCell, progressCell, amountCell, messageCell, actionCell);
            body.appendChild(row);
        });
    }

    async function cancelTask(task) {
        if (!task || !window.confirm(`确定取消任务“${task.Title || task.Id}”吗？`)) {
            return;
        }

        try {
            await requestJson(`/api/tasks/${encodeURIComponent(task.Id)}/cancel`, { method: 'POST' });
            toast('已请求取消任务', 'info');
            fetchTasks();
        } catch (error) {
            toast(error.message || '取消任务失败', 'error');
        }
    }

    async function clearTasks(mode) {
        const label = mode === 'all' ? '全部任务（包括运行中的任务）' : '已完成/失败/已取消的任务';
        if (!window.confirm(`确定清理${label}吗？`)) {
            return;
        }

        try {
            const result = await requestJson(`/api/tasks/clear?mode=${mode === 'all' ? 'all' : 'completed'}`, { method: 'POST' });
            toast(result.Message || '任务队列已清理', 'success');
            fetchTasks();
        } catch (error) {
            toast(error.message || '清理任务队列失败', 'error');
        }
    }

    async function cleanupTaskStaging() {
        if (!window.confirm('确定清理 task-staging 中没有活动任务关联的暂存目录吗？')) {
            return;
        }

        try {
            const result = await requestJson('/api/tasks/cleanup-staging', { method: 'POST' });
            toast(result.Message || '暂存目录已清理', 'success');
        } catch (error) {
            toast(error.message || '清理暂存目录失败', 'error');
        }
    }

    async function fetchTools() {
        const iRequestSeq = ++state.toolsRequestSeq;
        try {
            const data = await requestJson('/api/tools');
            if (iRequestSeq !== state.toolsRequestSeq) {
                return;
            }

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
                <span class="tool-name">${escapeHtml(tool.Name || '未命名工具')}${tool.IsAdminOnly ? '<span class="tool-admin-badge">ADMIN</span>' : ''}</span>
                <span class="tool-foot"><span>RUN TOOL</span><span class="tool-arrow">→</span></span>
            `;
            tile.addEventListener('click', () => openToolModal(tool));
            grid.appendChild(tile);
        });
    }

    function safeIconUrl(url) {
        const value = String(url || '');
        return value.startsWith('/api/icon?') ? value : '/api/icon?path=Icons%2Fcontrolpanel.png';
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

    function wireFeatureControls() {
        const procFilter = $('procFilter');
        if (procFilter) {
            procFilter.addEventListener('input', (event) => {
                state.processFilter = event.target.value;
                renderProcesses();
            });
        }
        $$('#procMode button').forEach((button) => {
            button.addEventListener('click', () => {
                state.processMode = button.dataset.mode === 'tree' ? 'tree' : 'list';
                $$('#procMode button').forEach((item) => item.classList.toggle('is-active', item === button));
                renderProcesses();
            });
        });
        const procInterval = $('procInterval');
        if (procInterval) {
            procInterval.addEventListener('change', () => {
                state.processInterval = Number(procInterval.value) || 0;
                if (state.page === 'processes') {
                    scheduleProcessRefresh();
                }
                renderProcesses();
            });
        }
        $('procRefresh')?.addEventListener('click', () => fetchProcesses(true));
        $('procKill')?.addEventListener('click', killSelectedProcesses);
        $('procSelectAll')?.addEventListener('change', (event) => {
            const checked = Boolean(event.target.checked);
            $$('#procList input[type="checkbox"]').forEach((checkbox) => {
                const pid = Number(checkbox.dataset.pid);
                if (!Number.isFinite(pid)) {
                    return;
                }
                if (checked) {
                    state.processSelected.add(pid);
                } else {
                    state.processSelected.delete(pid);
                }
            });
            renderProcesses();
        });

        $('netFilter')?.addEventListener('input', (event) => {
            state.networkFilter = event.target.value;
            renderNetwork();
        });
        const netInterval = $('netInterval');
        if (netInterval) {
            netInterval.addEventListener('change', () => {
                state.networkInterval = Number(netInterval.value) || 0;
                if (state.page === 'network') {
                    scheduleNetworkRefresh();
                }
                renderNetwork();
            });
        }
        $('netRefresh')?.addEventListener('click', () => fetchNetwork(true));

        $('fileRefresh')?.addEventListener('click', () => fetchFileMonitors(true));
        $('fileAdd')?.addEventListener('click', openFileAddModal);
        $('fileKeyword')?.addEventListener('input', (event) => {
            if (/[*?]/.test(event.target.value)) {
                $('fileWildcard').checked = true;
            }
        });

        $('deviceRefresh')?.addEventListener('click', () => fetchDevices(true));
        $('deviceFilter')?.addEventListener('input', (event) => {
            state.deviceFilter = event.target.value;
            renderDevices();
        });
        $$('#deviceMode button').forEach((button) => {
            button.addEventListener('click', () => {
                state.deviceMode = button.dataset.mode === 'tree' ? 'tree' : 'list';
                $$('#deviceMode button').forEach((item) => item.classList.toggle('is-active', item === button));
                renderDevices();
            });
        });

        $('fileManagerRefresh')?.addEventListener('click', () => fetchFileManager(state.fileManagerPath));
        $('fileUp')?.addEventListener('click', () => {
            if (state.fileManager?.ParentPath) {
                fetchFileManager(state.fileManager.ParentPath);
            }
        });
        $('fileGo')?.addEventListener('click', () => {
            const target = $('filePathInput').value.trim();
            if (target) {
                fetchFileManager(target);
            }
        });
        $('filePathInput')?.addEventListener('keydown', (event) => {
            if (event.key === 'Enter') {
                event.preventDefault();
                const target = event.target.value.trim();
                if (target) {
                    fetchFileManager(target);
                }
            }
        });
        $('fileRoots')?.addEventListener('change', (event) => {
            if (event.target.value) {
                fetchFileManager(event.target.value);
            }
        });
        $('fileUploadOpen')?.addEventListener('click', openFileUploadModal);
        $('fileUploadCloseX')?.addEventListener('click', () => closeModal('fileUploadModal'));
        $('fileUploadCancel')?.addEventListener('click', () => closeModal('fileUploadModal'));
        $('fileUploadSubmit')?.addEventListener('click', submitFileUpload);
        $('filePermissionCloseX')?.addEventListener('click', () => closeModal('filePermissionModal'));
        $('filePermissionCancel')?.addEventListener('click', () => closeModal('filePermissionModal'));
        $('filePermissionSubmit')?.addEventListener('click', submitFilePermission);
        $('fileMkdirOpen')?.addEventListener('click', openFileMkdirModal);
        $('fileMkdirCloseX')?.addEventListener('click', () => closeModal('fileMkdirModal'));
        $('fileMkdirCancel')?.addEventListener('click', () => closeModal('fileMkdirModal'));
        $('fileMkdirSubmit')?.addEventListener('click', submitFileMkdir);
        $('fileOperationCloseX')?.addEventListener('click', () => closeModal('fileOperationModal'));
        $('fileOperationCancel')?.addEventListener('click', () => closeModal('fileOperationModal'));
        $('fileOperationSubmit')?.addEventListener('click', submitFileOperation);
        $('fileMove')?.addEventListener('click', () => openFileOperationModal('move'));
        $('fileCopy')?.addEventListener('click', () => openFileOperationModal('copy'));
        $('fileArchive')?.addEventListener('click', () => openFileOperationModal('archive'));
        $('fileExtract')?.addEventListener('click', () => openFileOperationModal('extract'));
        $('fileDeleteSelected')?.addEventListener('click', deleteSelectedFiles);
        $('fileSelectAll')?.addEventListener('change', (event) => {
            const checked = Boolean(event.target.checked);
            $$('#fileManagerList input[type="checkbox"]').forEach((checkbox) => {
                const path = checkbox.dataset.path;
                if (!path) {
                    return;
                }
                if (checked) {
                    state.fileSelected.add(path);
                } else {
                    state.fileSelected.delete(path);
                }
                checkbox.checked = checked;
            });
            updateFileSelection();
        });
        $('fileArchiveFormat')?.addEventListener('change', (event) => {
            const input = $('fileArchiveName');
            const base = input.value.replace(/\.(zip|tar|tar\.gz|tgz)$/i, '');
            input.value = `${base || 'archive'}.${event.target.value}`;
        });

        $('tasksRefresh')?.addEventListener('click', () => fetchTasks());
        $('tasksCleanupStaging')?.addEventListener('click', cleanupTaskStaging);
        $('tasksClearCompleted')?.addEventListener('click', () => clearTasks('completed'));
        $('tasksClearAll')?.addEventListener('click', () => clearTasks('all'));
        $('terminalReconnect')?.addEventListener('click', connectTerminal);
        $('terminalClear')?.addEventListener('click', () => {
            const output = $('terminalOutput');
            if (output) {
                output.textContent = '';
            }
            $('terminalInput')?.focus();
        });
        $('terminalInput')?.addEventListener('keydown', (event) => {
            if (event.key === 'Enter') {
                event.preventDefault();
                sendTerminalCommand();
            } else if (event.key === 'ArrowUp') {
                event.preventDefault();
                if (state.terminalHistory.length > 0) {
                    state.terminalHistoryIndex = Math.max(0, state.terminalHistoryIndex - 1);
                    event.target.value = state.terminalHistory[state.terminalHistoryIndex] || '';
                }
            } else if (event.key === 'ArrowDown') {
                event.preventDefault();
                state.terminalHistoryIndex = Math.min(state.terminalHistory.length, state.terminalHistoryIndex + 1);
                event.target.value = state.terminalHistory[state.terminalHistoryIndex] || '';
            }
        });
        $('terminalOutput')?.addEventListener('click', () => $('terminalInput')?.focus());

        $('userRefresh')?.addEventListener('click', () => fetchUserManagement());
        $('userFilter')?.addEventListener('input', (event) => {
            state.userFilter = event.target.value;
            renderUserManagement();
        });
        $$('#userViewMode button').forEach((button) => {
            button.addEventListener('click', () => {
                state.userViewMode = button.dataset.mode === 'groups' ? 'groups' : 'users';
                $$('#userViewMode button').forEach((item) => item.classList.toggle('is-active', item === button));
                renderUserManagement();
            });
        });
        $('userCreate')?.addEventListener('click', () => {
            if (state.userViewMode === 'groups') {
                openGroupModal();
            } else {
                openUserModal();
            }
        });
        $('userModalCloseX')?.addEventListener('click', () => closeModal('userModal'));
        $('userModalCancel')?.addEventListener('click', () => closeModal('userModal'));
        $('userModalSubmit')?.addEventListener('click', submitUserModal);
        $('userDeleteCloseX')?.addEventListener('click', () => closeModal('userDeleteModal'));
        $('userDeleteCancel')?.addEventListener('click', () => closeModal('userDeleteModal'));
        $('userDeleteSubmit')?.addEventListener('click', submitUserDelete);
        $('groupModalCloseX')?.addEventListener('click', () => closeModal('groupModal'));
        $('groupModalCancel')?.addEventListener('click', () => closeModal('groupModal'));
        $('groupModalSubmit')?.addEventListener('click', submitGroupModal);
    }

    function wireModals() {
        $('toolClose').addEventListener('click', () => closeModal('toolModal'));
        $('toolCancel').addEventListener('click', () => closeModal('toolModal'));
        $('toolSubmit').addEventListener('click', submitTool);

        $('resultClose').addEventListener('click', () => closeModal('resultModal'));
        $('resultCloseX').addEventListener('click', () => closeModal('resultModal'));

        $('mountCloseX').addEventListener('click', () => closeModal('mountModal'));
        $('mountCancel').addEventListener('click', () => closeModal('mountModal'));
        $('diskClose').addEventListener('click', () => closeModal('diskModal'));
        $('diskCloseX').addEventListener('click', () => closeModal('diskModal'));
        $('usageClose').addEventListener('click', closeUsageModal);
        $('usageCloseX').addEventListener('click', closeUsageModal);
        $('usageUp').addEventListener('click', () => {
            if (state.usagePath && state.usagePath !== state.usageRoot) {
                fetchDiskUsage(usageParentPath(state.usagePath));
            }
        });
        $('fileAddCloseX').addEventListener('click', () => closeModal('fileAddModal'));
        $('fileAddCancel').addEventListener('click', () => closeModal('fileAddModal'));
        $('fileAddSubmit').addEventListener('click', submitFileMonitor);
        $('fileDetailClose').addEventListener('click', () => closeModal('fileDetailModal'));
        $('fileDetailCloseX').addEventListener('click', () => closeModal('fileDetailModal'));
        $('mountSubmit').addEventListener('click', submitMount);
        $('mountName').addEventListener('input', (event) => {
            if (state.mountAdminMode) {
                return;
            }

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
        state.mountAdminMode = state.adminMode;

        const input = $('mountName');
        const prefix = $('mountPrefix');
        const hint = $('mountHint');
        const icon = $('mountIcon');
        const sDefaultName = defaultMountName(device).replace(/[^A-Za-z0-9._-]/g, '');
        setText('mountDevice', device);

        if (state.mountAdminMode) {
            input.value = `/mnt/${sDefaultName || 'data'}`;
            input.maxLength = 512;
            input.placeholder = '/data';
            if (prefix) {
                prefix.hidden = true;
            }
            if (hint) {
                hint.textContent = '管理员模式：可输入任意绝对路径；目录不存在时会自动创建，关键系统路径会被拒绝。';
            }
            if (icon) {
                icon.textContent = 'PATH';
            }
        } else {
            input.value = sDefaultName;
            input.maxLength = 64;
            input.placeholder = 'data1';
            if (prefix) {
                prefix.hidden = false;
            }
            if (hint) {
                hint.textContent = '挂载点必须位于 /mnt/ 下，只允许字母、数字、点、下划线与短横线。';
            }
            if (icon) {
                icon.textContent = '/mnt';
            }
        }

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
            toast(state.mountAdminMode ? '请输入挂载点绝对路径' : '请输入挂载点名称', 'warning');
            return;
        }

        if (state.mountAdminMode && !name.startsWith('/')) {
            toast('管理员模式挂载需要输入以 / 开头的绝对路径', 'warning');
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
        wireMobileNav();
        wireModals();
        wireRangeControls();
        wireAdminControls();
        wireFeatureControls();
        updateClock();
        window.setInterval(updateClock, 1000);

        renderChart($('cpuChart'), [], { percent: true, axisKind: 'percent', chartId: 'cpu' });
        renderChart($('memChart'), [], { percent: true, axisKind: 'percent', chartId: 'memory' });
        renderChart($('netChart'), [], { percent: false, axisKind: 'rate', chartId: 'network' });
        renderChart($('tempChart'), [], { percent: false, axisKind: 'temperature', chartId: 'temperature', emptyText: '等待温度数据…' });

        switchPage(currentPageFromHash(), false);
        fetchOverview();
        fetchHistory();
        scheduleHistoryPolling();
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
