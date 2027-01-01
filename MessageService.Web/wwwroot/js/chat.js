(() => {
    'use strict';

    const POLL_INTERVAL_MS = 3000;
    // 側欄（新群組/預覽/排序）不需要跟訊息輪詢一樣即時，且 /api/groups 一次要跑好幾個查詢，
    // 沒必要用同一個頻率打
    const GROUP_POLL_INTERVAL_MS = 10000;
    // 尚未解析的名稱／頭貼（成員與群組本身）跟著 3 秒的訊息輪詢一起查，不另開計時器。
    // 剛進一個新群組時後端多半正在背景抓名稱，前幾輪查得密一點，畫面上的 Id 才會很快換成名字；
    // 之後降頻，避免「本來就解析不到的對象」長期每 3 秒打一次 API
    const PROFILE_FAST_POLL_ROUNDS = 5;
    // 降頻後每幾輪訊息輪詢查一次（10 × 3 秒 ＝ 30 秒）
    const PROFILE_SLOW_POLL_EVERY = 10;
    // 同一個成員最多試這麼多輪就放棄，避免解析不到的人被無限期輪詢
    const MEMBER_RESOLVE_MAX_ATTEMPTS = 10;
    // 目前群組的名稱／頭貼最多試這麼多輪就放棄，語意同上
    const GROUP_RESOLVE_MAX_ATTEMPTS = 10;
    const NEAR_BOTTOM_THRESHOLD_PX = 80;
    const NEAR_TOP_THRESHOLD_PX = 40;
    const INITIAL_DAYS = 3;
    const LOAD_MORE_DAYS = 7;
    // 與 MessagesController.MaxDays 對齊；超過就別再放大視窗，免得按鈕變成按了沒反應
    const MAX_DAYS_WINDOW = 3650;
    // 與後端 MessagesController.MaxStatusIds 一致；超過的話整串 ?ids= 會撞上 IIS 預設的
    // maxQueryString（2048），而且失敗後那些內容會永遠卡在載入中，因為狀態輪詢再也回不來
    const STATUS_POLL_BATCH_SIZE = 100;
    // 與後端 MessagesController.MessageWindowLimit 對齊
    const MESSAGE_WINDOW_LIMIT = 500;
    // 與後端 MessagesController.SearchCandidateLimit 對齊
    const SEARCH_CANDIDATE_LIMIT = 300;
    const AVATAR_COLORS = ['#f28b82', '#fbbc04', '#34a853', '#4285f4', '#a142f4', '#ff6d01', '#00acc1', '#c2185b'];
    const GROUP_AVATAR_COLOR = '#9AACC2';
    const FONT_SIZE_STORAGE_KEY = 'chat-font-size';
    const FONT_SIZES = ['small', 'medium', 'large'];
    const DEFAULT_FONT_SIZE = 'medium';
    const HIGHLIGHT_FLOW_STORAGE_KEY = 'chat-highlight-flow';
    const HIGHLIGHT_COLORS_STORAGE_KEY = 'chat-highlight-colors';
    const HIGHLIGHT_OPACITY_STORAGE_KEY = 'chat-highlight-opacity';
    const DEFAULT_HIGHLIGHT_OPACITY = 0.5;
    // 強度的合法區間只有這一份定義：settings.js 透過共享出口取用，
    // 設定頁滑桿的 min/max 也在初始化時由 JS 依這兩個值填上
    const HIGHLIGHT_OPACITY_MIN = 0.1;
    const HIGHLIGHT_OPACITY_MAX = 1;
    // 顏色數量上限只有這一份定義，設定頁透過共享出口取用
    const MAX_HIGHLIGHT_COLORS = 8;
    const DEFAULT_HIGHLIGHT_COLORS = ['#06c755', '#ffc53d', '#ff6b57', '#a66cff'];
    const URL_REGEX = /(https?:\/\/[^\s]+)/g;

    // 對應後端 AvatarIconCatalog 的 IconKey；同一份代號清單，兩邊各自維護一份對照表
    const ICON_EMOJI = {
        bear: '🐻', cat: '🐱', rabbit: '🐰', bird: '🐦', deer: '🦌', penguin: '🐧',
        dolphin: '🐬', owl: '🦉', koala: '🐨', panda: '🐼', sheep: '🐑', otter: '🦦',
        hedgehog: '🦔', seal: '🦭', swan: '🦢', whale: '🐳', flower: '🌼',
        'cherry-blossom': '🌸', 'maple-leaf': '🍁', sunflower: '🌻', tulip: '🌷',
        clover: '🍀', 'ginkgo-leaf': '🍂', lotus: '🪷',
        group: '👥'
    };
    const UNKNOWN_AVATAR_EMOJI = '❔';

    const state = {
        groups: [],
        groupId: null,
        oldestId: null,
        newestId: null,
        // 歷史檢視時「目前視窗內最新一則」的 id。不能重用 newestId——那個在歷史檢視下的語意是
        // 「即時輪詢的基準」，兩者在追上最新之前是不同的值
        windowNewestId: null,
        daysWindow: INITIAL_DAYS,
        hasMoreOlder: false,
        loadingOlder: false,
        loadingNewer: false,
        polling: false,
        groupsPolling: false,
        // 每次切換群組就 +1；非同步請求回來時若對不上，代表是前一個群組的過期回應，必須丟棄
        requestToken: 0,
        following: true,
        autoScrolling: false,
        unreadCount: 0,
        // 側欄各群組的「最後已讀訊息 Id」基準，每台裝置各自記在 localStorage（見 READ_STATE_KEY）。
        // 未讀數字本身由後端依這份基準計算，前端只負責維護基準
        readState: {},
        // 側欄收合狀態（expanded / rail / hidden）與展開時的寬度（px），皆存 localStorage
        sidebarState: 'expanded',
        sidebarWidth: 320,
        fullscreen: false,
        pendingDeleteModalHide: false,
        pendingHideUserModalHide: false,
        // 合併列的接續狀態：尾端那一組先不結算，下一批進來要能接上去（見 rules.js 的 tail）
        appendTail: null,
        trailingPendingCount: 0,
        mergedModalFocusId: null,
        // 進入全螢幕前手機版是否已在對話面板，離開時據此還原 mobile-chat-open
        hadMobileChatOpenBeforeFullscreen: false,
        pendingContentIds: new Set(),
        pendingMemberIds: new Set(),
        memberResolveAttempts: new Map(),
        memberPolling: false,
        // 名稱／頭貼解析輪詢的節奏：tick 是訊息輪詢的計數，round 是實際查過幾輪。
        // 兩者在沒有待解析對象時歸零，下次進到新群組才會重新從密集節奏開始
        profilePollTick: 0,
        profilePollRound: 0,
        groupResolveAttempts: 0,
        groupProfilePolling: false,
        chatHeaderData: null,
        lastAppendedDateKey: null,
        lastAppendedSenderId: null,
        connectionOk: true,
        // 從搜尋結果跳轉到歷史上下文時為 true：pollNewer 暫停把新訊息接到視窗尾端
        // （避免時間軸斷層），使用者要點「回到最新」整個重置回即時畫面才會恢復
        historicalView: false,
        noMoreNewer: false,
        // latch 生效當下該群組的 lastMessageId，用來判斷「是否有新訊息進來」
        noMoreNewerAt: null,
        searchScope: 'group',
        // 跟 requestToken 分開算——切群組不該讓正在飛的搜尋請求作廢，反之亦然
        searchRequestToken: 0,
        initialEmpty: false,
        // 全站規則（資料庫）與本機規則（localStorage）合併後的生效集合，形狀見 rules.js
        rules: [],
        // 高亮重掃與收回／編輯要對回訊息資料。存的是渲染用的同一個物件，合併列與尾端暫存
        // 也指向它，就地修改才不會在重畫時變回舊內容；清空清單時一併清掉
        messagesCache: new Map(),
        // 下一輪查收回／編輯的起點；null 代表目前畫面還沒有起點，不查
        changeCursor: null,
        groupsRefreshQueued: false
    };

    const els = {};

    function $(id) {
        return document.getElementById(id);
    }

    function showToast(message, isError) {
        const container = $('toast-container');
        if (!container) {
            return;
        }
        const toast = document.createElement('div');
        toast.className = 'toast align-items-center text-bg-' + (isError ? 'danger' : 'success') + ' border-0';
        toast.setAttribute('role', 'alert');

        const flex = document.createElement('div');
        flex.className = 'd-flex';
        const body = document.createElement('div');
        body.className = 'toast-body';
        body.textContent = message;
        flex.appendChild(body);
        toast.appendChild(flex);

        container.appendChild(toast);
        const instance = bootstrap.Toast.getOrCreateInstance(toast, { delay: 2500 });
        instance.show();
        toast.addEventListener('hidden.bs.toast', () => toast.remove());
    }

    window.messageServiceToast = showToast;

    // === 訊息高亮色彩處理與共享出口 ===

    function normalizeHexColor(color) {
        if (!color || typeof color !== 'string') {
            return null;
        }
        const trimmed = color.trim().toLowerCase();
        return /^#[0-9a-f]{6}$/.test(trimmed) ? trimmed : null;
    }

    // 把 #rrggbb 轉成帶透明度的 rgba()，給發光陰影用——邊框是漸層，
    // 光暈取第一個顏色就好，不然多色光暈疊在一起會糊成一團灰
    function hexToGlow(hex, alpha) {
        const value = normalizeHexColor(hex);
        if (!value) {
            return `rgba(6, 199, 85, ${alpha})`;
        }
        const r = parseInt(value.slice(1, 3), 16);
        const g = parseInt(value.slice(3, 5), 16);
        const b = parseInt(value.slice(5, 7), 16);
        return `rgba(${r}, ${g}, ${b}, ${alpha})`;
    }

    // 光暈透明度統一以 opacity * 0.7 計算，聊天頁與設定頁預覽共用
    function computeHighlightGlow(hex, opacity) {
        return hexToGlow(hex, opacity * 0.7);
    }

    function buildHighlightGradient(colors, opacity = DEFAULT_HIGHLIGHT_OPACITY) {
        const list = (colors && colors.length > 0) ? colors : DEFAULT_HIGHLIGHT_COLORS;
        const rgbaColors = list.map(c => hexToGlow(c, opacity));
        if (rgbaColors.length === 1) {
            return `linear-gradient(135deg, ${rgbaColors[0]}, ${rgbaColors[0]})`;
        }
        return `linear-gradient(135deg, ${rgbaColors.join(', ')})`;
    }

    function loadHighlightFlow() {
        try {
            const saved = localStorage.getItem(HIGHLIGHT_FLOW_STORAGE_KEY);
            return saved === null ? true : saved === '1';
        } catch {
            return true;
        }
    }

    function loadHighlightColors() {
        try {
            const saved = localStorage.getItem(HIGHLIGHT_COLORS_STORAGE_KEY);
            if (saved) {
                const parsed = JSON.parse(saved);
                if (Array.isArray(parsed)) {
                    const normalized = parsed.map(normalizeHexColor).filter(Boolean);
                    if (normalized.length > 0) {
                        return normalized.slice(0, MAX_HIGHLIGHT_COLORS);
                    }
                }
            }
        } catch {
        }
        return [...DEFAULT_HIGHLIGHT_COLORS];
    }

    // 合法區間的判定只有這一份，三個呼叫端（讀 localStorage、設定頁預覽、滑桿事件）共用
    function clampHighlightOpacity(value) {
        if (!Number.isFinite(value)) {
            return DEFAULT_HIGHLIGHT_OPACITY;
        }
        return Math.min(HIGHLIGHT_OPACITY_MAX, Math.max(HIGHLIGHT_OPACITY_MIN, value));
    }

    function loadHighlightOpacity() {
        try {
            const saved = localStorage.getItem(HIGHLIGHT_OPACITY_STORAGE_KEY);
            if (saved !== null) {
                return clampHighlightOpacity(parseFloat(saved));
            }
        } catch {
        }
        return DEFAULT_HIGHLIGHT_OPACITY;
    }

    function applyHighlightVisualSettings() {
        const colors = loadHighlightColors();
        const flowEnabled = loadHighlightFlow();
        const opacity = loadHighlightOpacity();
        const gradient = buildHighlightGradient(colors, opacity);
        const glow = computeHighlightGlow(colors[0], opacity);

        document.documentElement.style.setProperty('--highlight-gradient', gradient);
        document.documentElement.style.setProperty('--highlight-glow', glow);
        document.documentElement.classList.toggle('highlight-flowing', flowEnabled);
    }

    window.messageServiceHighlight = {
        buildHighlightGradient,
        hexToGlow,
        computeHighlightGlow,
        normalizeHexColor,
        loadHighlightFlow,
        loadHighlightColors,
        loadHighlightOpacity,
        applyHighlightVisualSettings,
        HIGHLIGHT_FLOW_STORAGE_KEY,
        HIGHLIGHT_COLORS_STORAGE_KEY,
        HIGHLIGHT_OPACITY_STORAGE_KEY,
        clampHighlightOpacity,
        HIGHLIGHT_OPACITY_MIN,
        HIGHLIGHT_OPACITY_MAX,
        DEFAULT_HIGHLIGHT_COLORS,
        DEFAULT_HIGHLIGHT_OPACITY,
        MAX_HIGHLIGHT_COLORS
    };

    // === 通用快捷選單（Context Menu）===

    let activeContextMenu = null;

    function closeContextMenu() {
        if (!activeContextMenu) {
            return;
        }
        activeContextMenu.cleanup();
        activeContextMenu.element.remove();
        activeContextMenu = null;
    }

    function showContextMenu(anchorEvent, items) {
        closeContextMenu();
        if (!items || items.length === 0) {
            return;
        }

        const menu = document.createElement('div');
        menu.className = 'context-menu';
        menu.setAttribute('role', 'menu');
        menu.tabIndex = -1;

        for (const item of items) {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'context-menu-item' + (item.danger ? ' context-menu-item-danger' : '');
            btn.setAttribute('role', 'menuitem');
            btn.textContent = item.label;
            btn.addEventListener('click', (e) => {
                e.stopPropagation();
                closeContextMenu();
                if (typeof item.onSelect === 'function') {
                    item.onSelect();
                }
            });
            menu.appendChild(btn);
        }

        menu.style.visibility = 'hidden';
        menu.style.left = '0px';
        menu.style.top = '0px';
        document.body.appendChild(menu);

        const rect = menu.getBoundingClientRect();
        const menuWidth = rect.width;
        const menuHeight = rect.height;
        const viewportWidth = window.innerWidth;
        const viewportHeight = window.innerHeight;

        const clickX = anchorEvent.clientX ?? 0;
        const clickY = anchorEvent.clientY ?? 0;

        let posX = clickX;
        let posY = clickY;

        if (posX + menuWidth > viewportWidth) {
            posX = Math.max(0, clickX - menuWidth);
        }
        if (posY + menuHeight > viewportHeight) {
            posY = Math.max(0, clickY - menuHeight);
        }

        menu.style.left = `${posX}px`;
        menu.style.top = `${posY}px`;
        menu.style.visibility = '';

        // 鍵盤導航：↑↓ 在項目間移動，Enter 觸發，Esc 關閉
        const handleKeyDown = (e) => {
            const buttons = Array.from(menu.querySelectorAll('.context-menu-item:not(:disabled)'));
            if (buttons.length === 0) {
                return;
            }
            const currentIndex = buttons.indexOf(document.activeElement);
            if (e.key === 'ArrowDown') {
                e.preventDefault();
                const nextIndex = (currentIndex + 1) % buttons.length;
                buttons[nextIndex]?.focus();
            } else if (e.key === 'ArrowUp') {
                e.preventDefault();
                const prevIndex = (currentIndex - 1 + buttons.length) % buttons.length;
                buttons[prevIndex]?.focus();
            } else if (e.key === 'Escape') {
                e.preventDefault();
                closeContextMenu();
            }
        };

        const handlePointerDownOutside = (e) => {
            if (!menu.contains(e.target)) {
                closeContextMenu();
            }
        };

        const handleScrollOrResize = () => {
            closeContextMenu();
        };

        menu.addEventListener('keydown', handleKeyDown);
        window.addEventListener('scroll', handleScrollOrResize, { capture: true, passive: true });
        window.addEventListener('resize', handleScrollOrResize, { passive: true });

        const timer = setTimeout(() => {
            document.addEventListener('pointerdown', handlePointerDownOutside, true);
        }, 0);

        const cleanup = () => {
            clearTimeout(timer);
            menu.removeEventListener('keydown', handleKeyDown);
            document.removeEventListener('pointerdown', handlePointerDownOutside, true);
            window.removeEventListener('scroll', handleScrollOrResize, { capture: true });
            window.removeEventListener('resize', handleScrollOrResize);
        };

        activeContextMenu = { element: menu, cleanup };

        // 自動聚焦第一項
        const firstBtn = menu.querySelector('.context-menu-item');
        if (firstBtn) {
            firstBtn.focus();
        }
    }

    function showGroupContextMenu(anchorEvent, group) {
        const items = [
            {
                label: '刪除歷史訊息',
                danger: false,
                onSelect: () => openDeleteModal('messages', group)
            },
            {
                label: '刪除群組',
                danger: true,
                onSelect: () => openDeleteModal('group', group)
            }
        ];
        showContextMenu(anchorEvent, items);
    }

    // === 訊息高亮規則與選單 ===

    // 規則的判定邏輯集中在 rules.js（同一份也給 Node 測試用），這裡只負責載入與接線
    const rulesApi = window.messageServiceRules;

    // 生效規則＝全站規則（資料庫）與本機規則（localStorage）的聯集。
    // 全站載入失敗時本機規則仍要生效——那些是使用者在這台機器上設的，
    // 沒有理由因為伺服器暫時有問題就一起失效
    async function loadRules() {
        const localRules = rulesApi.loadLocalRules(localStorage, (msg, err) => console.warn(msg, err));
        let globalRules = [];
        try {
            globalRules = await fetchJson('api/settings/rules');
        } catch (err) {
            console.warn('載入全站規則失敗，本輪只套用本機規則：', err);
        }
        state.rules = rulesApi.mergeRules(globalRules, localRules);
    }

    // 命中判定全部委由 rules.js（本機規則與全站規則在 state.rules 裡已經合併過），
    // 這裡只補上「目前群組」這個上下文
    function matchedHighlightKeywords(message) {
        return rulesApi.matchedKeywords(state.rules, 'HighlightKeyword', message, state.groupId);
    }

    function isHighlighted(message) {
        return rulesApi.isHighlighted(state.rules, message, state.groupId);
    }

    function refreshHighlightClasses() {
        if (!els.messageList) {
            return;
        }
        const rows = els.messageList.querySelectorAll('.message-row');
        for (const row of rows) {
            const id = Number(row.dataset.messageId);
            const message = state.messagesCache.get(id);
            if (!message) {
                continue;
            }
            const bubble = row.querySelector('.bubble');
            if (bubble) {
                bubble.classList.toggle('highlighted', isHighlighted(message));
            }
        }

        // 合併列沒有 .bubble，也不只對應一則訊息：任一成員命中就整列發光
        for (const merged of els.messageList.querySelectorAll('.merged-row')) {
            const ids = (merged.dataset.messageIds || '').split(',').map(Number);
            const anyHit = ids.some(id => {
                const message = state.messagesCache.get(id);
                return message ? isHighlighted(message) : false;
            });
            merged.classList.toggle('highlighted', anyHit);
        }
    }

    // 找出某人在指定範圍下的高亮規則（可能同時有全站與本機各一條）。
    // groupId 傳 null 代表「全部群組」那一條
    function findUserHighlightRules(userId, groupId) {
        return state.rules.filter(r =>
            r.kind === 'HighlightUser'
            && r.userId === userId
            && (groupId === null ? r.applyToAllGroups : !r.applyToAllGroups && r.groupIds.includes(groupId)));
    }

    function showAvatarContextMenu(anchorEvent, message) {
        if (!message || !message.userId) {
            return;
        }

        const allGroupRules = findUserHighlightRules(message.userId, null);
        const currentGroupRules = state.groupId
            ? findUserHighlightRules(message.userId, state.groupId)
            : [];

        const items = [];

        // 選單只問範圍，不問要存到全站還是本機——儲存位置由設定頁的偏好決定，
        // 每次右鍵都要多選一次會讓這個「快速加入」的入口變得不快
        if (allGroupRules.length > 0) {
            items.push({
                label: '取消高亮（全部群組）',
                danger: false,
                onSelect: () => removeHighlightUserRules(allGroupRules, 'all')
            });
        } else {
            items.push({
                label: '高亮此人（全部群組）',
                danger: false,
                onSelect: () => addHighlightUser(message.userId, null)
            });
        }

        if (state.groupId) {
            if (currentGroupRules.length > 0) {
                items.push({
                    label: '取消高亮（目前群組）',
                    danger: false,
                    onSelect: () => removeHighlightUserRules(currentGroupRules, 'current')
                });
            } else {
                items.push({
                    label: '高亮此人（目前群組）',
                    danger: false,
                    onSelect: () => addHighlightUser(message.userId, state.groupId)
                });
            }
        }

        // 隱藏此人只提供「全部群組」一種範圍：被隱藏的人訊息會從畫面消失，右鍵選單也跟著消失，
        // 逐群組隱藏會讓「我到底在哪些群組隱藏過誰」變得無從得知。要細緻控制請到設定頁
        const hideRules = state.rules.filter(r =>
            r.kind === 'HideUser' && r.userId === message.userId && r.applyToAllGroups);
        if (hideRules.length > 0) {
            items.push({
                label: '取消隱藏此人',
                danger: false,
                onSelect: () => removeHideUserRules(hideRules)
            });
        } else {
            items.push({
                label: '隱藏此人（全部群組）',
                danger: true,
                onSelect: () => openHideUserModal(message)
            });
        }

        showContextMenu(anchorEvent, items);
    }

    function openHideUserModal(message) {
        els.hideUserModalP1.textContent = `即將隱藏「${message.displayName}」在所有群組的訊息。`;
        els.hideUserConfirmBtn.disabled = false;
        els.hideUserCancelBtn.disabled = false;
        els.hideUserCloseBtn.disabled = false;
        els.hideUserConfirmBtn.onclick = () => executeHideUser(message.userId);

        state.pendingHideUserModalHide = false;
        bootstrap.Modal.getOrCreateInstance(els.hideUserModal, {
            backdrop: 'static',
            keyboard: false
        }).show();
    }

    function hideHideUserModal() {
        const instance = bootstrap.Modal.getInstance(els.hideUserModal);
        if (!instance) {
            return;
        }
        state.pendingHideUserModalHide = true;
        instance.hide();
    }

    async function executeHideUser(userId) {
        els.hideUserConfirmBtn.disabled = true;
        els.hideUserConfirmBtn.textContent = '處理中…';
        els.hideUserCancelBtn.disabled = true;
        els.hideUserCloseBtn.disabled = true;

        try {
            const response = await fetch('api/settings/rules', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    kind: 'HideUser',
                    userId,
                    applyToAllGroups: true,
                    groupIds: []
                })
            });
            if (!response.ok) {
                showToast('操作失敗，請稍後再試', true);
                return;
            }
            // 隱藏會改變後端回傳的內容（未讀、預覽、搜尋都跟著變），整個視窗重載最單純
            await loadRules();
            hideHideUserModal();
            showToast('已隱藏此人的訊息');
            if (state.groupId) {
                selectGroup(state.groupId);
            }
            pollGroups();
        } catch {
            showToast('操作失敗，請稍後再試', true);
        } finally {
            els.hideUserConfirmBtn.textContent = '確定隱藏';
        }
    }

    async function removeHideUserRules(rules) {
        let allRemoved = true;
        for (const rule of rules) {
            try {
                const response = await fetch(`api/settings/rules/${encodeURIComponent(rule.id)}`, {
                    method: 'DELETE'
                });
                if (!response.ok && response.status !== 404) {
                    allRemoved = false;
                }
            } catch {
                allRemoved = false;
            }
        }

        await loadRules();
        showToast(allRemoved ? '已取消隱藏' : '部分規則移除失敗，請稍後再試', !allRemoved);
        if (state.groupId) {
            selectGroup(state.groupId);
        }
        pollGroups();
    }

    async function addHighlightUser(userId, groupId) {
        const storeLocally = rulesApi.loadDefaultStore(localStorage) === 'local';
        const scopeLabel = groupId === null ? '全部群組' : '目前群組';
        const storeLabel = storeLocally ? '本機' : '全站';

        if (storeLocally) {
            const created = rulesApi.addLocalRule(localStorage, {
                kind: 'HighlightUser',
                userId,
                applyToAllGroups: groupId === null,
                groupIds: groupId === null ? [] : [groupId]
            }, (msg) => showToast(msg, true));
            if (!created) {
                return;
            }
            state.rules.push(created);
            refreshHighlightClasses();
            showToast(`已將此人加入高亮（${scopeLabel}，${storeLabel}）`);
            return;
        }

        try {
            const response = await fetch('api/settings/rules', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    kind: 'HighlightUser',
                    userId,
                    applyToAllGroups: groupId === null,
                    groupIds: groupId === null ? [] : [groupId]
                })
            });
            if (!response.ok) {
                showToast('操作失敗，請稍後再試', true);
                return;
            }
            const created = await response.json();
            // API 對同一組合是冪等的，回來的可能是既有那一列——用 id 去重避免重複塞進快取
            const existsIndex = state.rules.findIndex(r => r.source === 'global' && r.id === created.id);
            const normalized = rulesApi.mergeRules([created], [])[0];
            if (existsIndex >= 0) {
                state.rules[existsIndex] = normalized;
            } else {
                state.rules.push(normalized);
            }

            refreshHighlightClasses();
            showToast(`已將此人加入高亮（${scopeLabel}，${storeLabel}）`);
        } catch {
            showToast('操作失敗，請稍後再試', true);
        }
    }

    // 同一個人在同一個範圍下可能同時有全站與本機規則（例如先前在兩邊各加過一次）。
    // 使用者按「取消高亮」的預期是「不要再高亮」，所以兩邊都要移除，不是只挑一條
    async function removeHighlightUserRules(rules, scope) {
        let allRemoved = true;
        for (const rule of rules) {
            if (rule.source === 'local') {
                if (!rulesApi.removeLocalRule(localStorage, rule.localId, (msg) => showToast(msg, true))) {
                    allRemoved = false;
                }
                continue;
            }
            try {
                const response = await fetch(`api/settings/rules/${encodeURIComponent(rule.id)}`, {
                    method: 'DELETE'
                });
                // 404 當成已經不在了，一樣算移除成功
                if (!response.ok && response.status !== 404) {
                    allRemoved = false;
                }
            } catch {
                allRemoved = false;
            }
        }

        const removedIds = new Set(rules.map(r => r.source === 'local' ? r.localId : r.id));
        state.rules = state.rules.filter(r => !removedIds.has(r.source === 'local' ? r.localId : r.id));
        refreshHighlightClasses();

        if (allRemoved) {
            showToast(scope === 'all' ? '已取消此人的高亮（全部群組）' : '已取消此人的高亮（目前群組）');
        } else {
            showToast('部分規則移除失敗，請稍後再試', true);
        }
    }

    // 右鍵與長按的共用觸發器：側欄群組項目與訊息頭貼共用同一套手勢
    // （桌面右鍵、手機長按 500ms、位移超過 10px 取消、長按後抑制那一次 click）。
    // openMenu 收到的參數只需要有 clientX／clientY，長按時會自己補上按下的座標。
    function attachContextMenuTriggers(el, openMenu, shouldIgnore) {
        let longPressTimer = null;
        let suppressNextClick = false;
        let startX = 0;
        let startY = 0;

        const cancelLongPress = () => {
            if (longPressTimer) {
                clearTimeout(longPressTimer);
                longPressTimer = null;
            }
        };

        el.addEventListener('contextmenu', (e) => {
            if (typeof shouldIgnore === 'function' && shouldIgnore(e)) {
                return;
            }
            e.preventDefault();
            e.stopPropagation();
            cancelLongPress();
            openMenu(e);
        });

        el.addEventListener('pointerdown', (e) => {
            if (e.button !== undefined && e.button !== 0) {
                return;
            }
            if (typeof shouldIgnore === 'function' && shouldIgnore(e)) {
                return;
            }
            e.stopPropagation();
            cancelLongPress();
            suppressNextClick = false;
            startX = e.clientX;
            startY = e.clientY;
            longPressTimer = setTimeout(() => {
                longPressTimer = null;
                suppressNextClick = true;
                openMenu({ clientX: startX, clientY: startY, target: e.target });
            }, 500);
        });

        el.addEventListener('pointermove', (e) => {
            if (!longPressTimer) {
                return;
            }
            if (Math.hypot(e.clientX - startX, e.clientY - startY) > 10) {
                cancelLongPress();
            }
        });

        el.addEventListener('pointerup', cancelLongPress);
        el.addEventListener('pointercancel', cancelLongPress);

        // 回傳「這一次 click 是不是長按帶出來的」，讓呼叫端決定要不要吞掉自己的 click 行為
        return function consumeSuppressedClick() {
            if (!suppressNextClick) {
                return false;
            }
            suppressNextClick = false;
            return true;
        };
    }

    // === 頁面內全螢幕模式 ===

    function isExcludedContextTarget(e) {
        const target = e?.target;
        if (!target || typeof target.closest !== 'function') {
            return false;
        }
        return Boolean(target.closest('.bubble, .avatar, .group-item, .search-panel, button, input, a, textarea, select, label'));
    }

    function showPanelContextMenu(anchorEvent) {
        if (isExcludedContextTarget(anchorEvent)) {
            return;
        }
        const items = [
            {
                label: state.fullscreen ? '關閉全螢幕' : '全螢幕',
                danger: false,
                onSelect: toggleFullscreen
            }
        ];
        showContextMenu(anchorEvent, items);
    }

    function enterFullscreen() {
        if (state.fullscreen) {
            return;
        }
        // 手機版的單欄切換靠 mobile-chat-open；全螢幕一定是看訊息，所以進來時補上，
        // 但離開時要還原成進來前的樣子，否則本來停在群組列表的人會被丟在空的對話面板
        state.hadMobileChatOpenBeforeFullscreen = els.chatApp.classList.contains('mobile-chat-open');
        state.fullscreen = true;
        els.chatApp.classList.add('fullscreen');
        els.chatApp.classList.add('mobile-chat-open');
        renderFullscreenGroupBar();
        const activeItem = els.fullscreenGroupBar?.querySelector('.fullscreen-group-item.active');
        if (activeItem) {
            activeItem.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'auto' });
        }
    }

    function exitFullscreen() {
        if (!state.fullscreen) {
            return;
        }
        state.fullscreen = false;
        els.chatApp.classList.remove('fullscreen');
        // 側欄的三態不需要還原：全螢幕期間收合鈕與分隔線都不可見，state.sidebarState 不會被改動，
        // 隱藏純粹是 CSS 的事，離開時 class 一拿掉就自動回到原本的樣子
        if (!state.hadMobileChatOpenBeforeFullscreen) {
            els.chatApp.classList.remove('mobile-chat-open');
        }
        state.hadMobileChatOpenBeforeFullscreen = false;
    }

    function toggleFullscreen() {
        if (state.fullscreen) {
            exitFullscreen();
        } else {
            enterFullscreen();
        }
    }

    // === 群組刪除／訊息清除對話框與收斂 ===

    function openDeleteModal(type, group) {
        const isMessagesOnly = type === 'messages';

        els.groupDeleteModalTitle.textContent = isMessagesOnly ? '刪除歷史訊息' : '刪除群組';
        els.groupDeleteConfirmBtn.textContent = isMessagesOnly ? '刪除歷史訊息' : '刪除群組';
        els.groupDeleteConfirmBtn.disabled = false;
        els.groupDeleteCancelBtn.disabled = false;
        els.groupDeleteModalCloseBtn.disabled = false;

        if (isMessagesOnly) {
            els.groupDeleteModalP1.textContent = `即將刪除「${group.displayName}」的全部歷史訊息，包含所有圖片、影片、語音與檔案。`;
            els.groupDeleteModalP2.textContent = '刪除後無法復原。群組的名稱、成員與設定會保留，但因為沒有訊息了，'
                + '群組會從左側清單消失，直到有新訊息才會重新出現。';
            els.groupDeleteModalP3.classList.add('d-none');
        } else {
            els.groupDeleteModalP1.textContent = `即將刪除「${group.displayName}」，包含該群組的全部歷史訊息、圖片、影片、語音、檔案、成員快取與匿名代號。`;
            els.groupDeleteModalP2.textContent = '刪除後無法復原。';
            els.groupDeleteModalP3.textContent = 'bot 仍在這個 LINE 群組時，之後的新訊息會讓群組重新出現。要永久停止收錄，請將 bot 退出該群組。';
            els.groupDeleteModalP3.classList.remove('d-none');
        }

        els.groupDeleteConfirmBtn.onclick = () => executeGroupDelete(type, group);

        // 不可逆操作：點背景與 Esc 都不關閉，只能按「取消」或「確認」離開，
        // 執行期間兩個按鈕都會被停用，避免中途關掉對話框卻不知道刪除有沒有完成
        state.pendingDeleteModalHide = false;
        const modalInstance = bootstrap.Modal.getOrCreateInstance(els.groupDeleteModal, {
            backdrop: 'static',
            keyboard: false
        });
        modalInstance.show();
    }

    // Bootstrap 在 modal 的淡入轉場還沒結束時會直接忽略 hide()（內部的 _isTransitioning 旗標）。
    // 刪除很快回來時（本機資料庫常常 50ms 內就完成）關閉指令就這樣被吞掉，
    // 對話框會永遠停在「處理中…」，但刪除其實已經做完了。轉場結束後補關一次。
    function hideDeleteModal() {
        const instance = bootstrap.Modal.getInstance(els.groupDeleteModal);
        if (!instance) {
            return;
        }

        // Bootstrap 在淡入轉場結束前呼叫 hide() 會被直接忽略。這裡不每次掛 once 監聯器
        // （hide() 有多條提早 return 的路徑，任何一條沒觸發 shown/hidden 就會留下殘留監聽器，
        // 等下一次開啟才引爆），改用一個旗標：初始化時掛好常駐的 shown.bs.modal 監聽，
        // 看到旗標就補關一次；openDeleteModal 開啟前一律清旗標，殘留不可能跨到下一次
        state.pendingDeleteModalHide = true;
        instance.hide();
    }

    async function executeGroupDelete(type, group) {
        els.groupDeleteConfirmBtn.disabled = true;
        els.groupDeleteConfirmBtn.textContent = '處理中…';
        els.groupDeleteCancelBtn.disabled = true;
        els.groupDeleteModalCloseBtn.disabled = true;

        const url = type === 'messages'
            ? `api/groups/${encodeURIComponent(group.groupId)}/messages`
            : `api/groups/${encodeURIComponent(group.groupId)}`;

        try {
            const response = await fetch(url, { method: 'DELETE' });

            if (response.status === 404) {
                hideDeleteModal();
                showToast('群組已不存在，清單已更新', true);
                if (state.groupId === group.groupId) {
                    resetChatPanel();
                }
                await refreshGroupList();
            } else if (!response.ok) {
                hideDeleteModal();
                showToast('刪除失敗，請稍後再試', true);
            } else {
                const result = await response.json();
                hideDeleteModal();
                const count = result?.messageCount ?? 0;
                if (type === 'messages') {
                    showToast(`已刪除「${group.displayName}」的 ${count} 則歷史訊息`);
                } else {
                    showToast(`已刪除群組「${group.displayName}」（${count} 則訊息）`);
                }
                if (state.groupId === group.groupId) {
                    resetChatPanel();
                }
                await refreshGroupList();
            }
        } catch {
            hideDeleteModal();
            showToast('刪除失敗，請稍後再試', true);
        } finally {
            els.groupDeleteConfirmBtn.disabled = false;
            els.groupDeleteConfirmBtn.textContent = type === 'messages' ? '刪除歷史訊息' : '刪除群組';
            els.groupDeleteCancelBtn.disabled = false;
            els.groupDeleteModalCloseBtn.disabled = false;
        }
    }

    function resetChatPanel() {
        stopAutoScroll();
        state.groupId = null;
        state.oldestId = null;
        state.newestId = null;
        state.windowNewestId = null;
        state.daysWindow = INITIAL_DAYS;
        state.hasMoreOlder = false;
        state.historicalView = false;
        state.noMoreNewer = false;
        state.noMoreNewerAt = null;
        state.requestToken++;

        updateHistoricalBanner();
        updateLoadNewerButton();
        setFollowing(true);
        clearMessageList();
        updateActiveGroupItem();
        updateChatHeader(null);
        updateLoadMoreButton();
        els.chatApp.classList.remove('mobile-chat-open');
    }

    async function fetchJson(url, options) {
        const response = await fetch(url, options);
        if (!response.ok) {
            throw new Error(`HTTP ${response.status} for ${url}`);
        }
        return response.json();
    }

    function setConnectionOk(ok) {
        if (ok === state.connectionOk) {
            return;
        }
        state.connectionOk = ok;
        els.connectionBanner.classList.toggle('d-none', ok);
        els.composerStatusDot.classList.toggle('offline', !ok);
        els.composerStatusText.textContent = ok ? '唯讀檢視模式・同步中' : '唯讀檢視模式・連線中斷';
    }

    function avatarColorFor(key) {
        let hash = 0;
        for (let i = 0; i < key.length; i++) {
            hash = (hash * 31 + key.charCodeAt(i)) >>> 0;
        }
        return AVATAR_COLORS[hash % AVATAR_COLORS.length];
    }

    // === 頭貼 / 代號圖示 ===
    // 有真實 pictureUrl 就優先顯示，並在載入失敗時 fallback 換成代號圖示；
    // 沒有 pictureUrl（遮蔽/匿名模式，或群組沒有快取到照片）就直接顯示圖示
    function buildAvatarElement(extraClassName, { pictureUrl, iconKey, colorSeed, isGroup }) {
        const el = document.createElement('div');
        el.className = 'avatar' + (extraClassName ? ` ${extraClassName}` : '');

        const applyIcon = () => {
            el.classList.add('avatar-icon');
            el.style.background = isGroup ? GROUP_AVATAR_COLOR : avatarColorFor(colorSeed || '?');
            el.textContent = ICON_EMOJI[iconKey] || (isGroup ? ICON_EMOJI.group : UNKNOWN_AVATAR_EMOJI);
        };

        if (pictureUrl) {
            const img = document.createElement('img');
            img.src = pictureUrl;
            img.alt = '';
            img.referrerPolicy = 'no-referrer';
            img.addEventListener('error', () => {
                el.innerHTML = '';
                applyIcon();
            }, { once: true });
            el.appendChild(img);
        } else {
            applyIcon();
        }

        return el;
    }

    function dateKey(iso) {
        const d = new Date(iso);
        return `${d.getFullYear()}-${d.getMonth()}-${d.getDate()}`;
    }

    function formatDateSeparator(iso) {
        const d = new Date(iso);
        const now = new Date();
        const today = new Date(now.getFullYear(), now.getMonth(), now.getDate());
        const that = new Date(d.getFullYear(), d.getMonth(), d.getDate());
        const diffDays = Math.round((today - that) / 86400000);
        if (diffDays === 0) return '今天';
        if (diffDays === 1) return '昨天';
        const weekday = ['日', '一', '二', '三', '四', '五', '六'][d.getDay()];
        return `${d.getMonth() + 1}/${d.getDate()}（${weekday}）`;
    }

    function formatTime(iso) {
        return new Date(iso).toLocaleTimeString('zh-TW', { hour: '2-digit', minute: '2-digit', hour12: false });
    }

    // 側欄的最後訊息時間仿 LINE：今天顯示時刻、昨天顯示「昨天」、更早顯示月/日
    function formatListTime(iso) {
        const d = new Date(iso);
        const now = new Date();
        const today = new Date(now.getFullYear(), now.getMonth(), now.getDate());
        const that = new Date(d.getFullYear(), d.getMonth(), d.getDate());
        const diffDays = Math.round((today - that) / 86400000);
        if (diffDays === 0) return formatTime(iso);
        if (diffDays === 1) return '昨天';
        return `${d.getMonth() + 1}/${d.getDate()}`;
    }

    function createDateSeparator(iso) {
        const sep = document.createElement('div');
        sep.className = 'date-separator';
        sep.dataset.dateKey = dateKey(iso);
        const span = document.createElement('span');
        span.textContent = formatDateSeparator(iso);
        sep.appendChild(span);
        return sep;
    }

    function createTruncatedNotice() {
        const notice = document.createElement('div');
        notice.className = 'truncated-notice';
        const span = document.createElement('span');
        span.textContent = `此區間訊息過多，先顯示最近 ${MESSAGE_WINDOW_LIMIT} 則，可繼續往前載入`;
        notice.appendChild(span);
        return notice;
    }

    // === 訊息內容渲染 ===

    // 純文字訊息把網址轉成可點連結，其餘一律當純文字節點，不解析 HTML（訊息內容是外部輸入）
    function appendLinkifiedText(container, text) {
        let lastIndex = 0;
        for (const match of text.matchAll(URL_REGEX)) {
            const url = match[0];
            if (match.index > lastIndex) {
                container.appendChild(document.createTextNode(text.slice(lastIndex, match.index)));
            }
            const link = document.createElement('a');
            link.href = url;
            link.textContent = url;
            link.target = '_blank';
            link.rel = 'noopener noreferrer';
            container.appendChild(link);
            lastIndex = match.index + url.length;
        }
        if (lastIndex < text.length) {
            container.appendChild(document.createTextNode(text.slice(lastIndex)));
        }
    }

    // 把 text 裡命中的關鍵字片段包成 <span class="highlight-keyword">，其餘為純文字節點。
    // 關鍵字已依長度由長到短排序，以先命中者為準、不巢狀包裹
    function buildKeywordHighlightedFragment(text, keywords) {
        const fragment = document.createDocumentFragment();
        if (!text || !keywords || keywords.length === 0) {
            fragment.appendChild(document.createTextNode(text ?? ''));
            return fragment;
        }

        const lowerText = text.toLowerCase();
        const intervals = [];

        for (const kw of keywords) {
            if (!kw) {
                continue;
            }
            const lowerKw = kw.toLowerCase();
            if (!lowerKw) {
                continue;
            }
            let cursor = 0;
            while (cursor < lowerText.length) {
                const idx = lowerText.indexOf(lowerKw, cursor);
                if (idx === -1) {
                    break;
                }
                const end = idx + lowerKw.length;
                const overlaps = intervals.some(iv => idx < iv.end && end > iv.start);
                if (!overlaps) {
                    intervals.push({ start: idx, end });
                }
                cursor = idx + 1;
            }
        }

        if (intervals.length === 0) {
            fragment.appendChild(document.createTextNode(text));
            return fragment;
        }

        intervals.sort((a, b) => a.start - b.start);

        let lastIndex = 0;
        for (const { start, end } of intervals) {
            if (start > lastIndex) {
                fragment.appendChild(document.createTextNode(text.slice(lastIndex, start)));
            }
            const span = document.createElement('span');
            span.className = 'highlight-keyword';
            span.textContent = text.slice(start, end);
            fragment.appendChild(span);
            lastIndex = end;
        }
        if (lastIndex < text.length) {
            fragment.appendChild(document.createTextNode(text.slice(lastIndex)));
        }

        return fragment;
    }

    // 對容器內不在 <a> 內部的文字節點進行關鍵字加粗放大標記
    function applyHighlightKeywordsToContainer(container, keywords) {
        if (!container || !keywords || keywords.length === 0) {
            return;
        }
        const walker = document.createTreeWalker(container, NodeFilter.SHOW_TEXT);
        const textNodes = [];
        let node = walker.nextNode();
        while (node) {
            if (!node.parentElement?.closest('a')) {
                textNodes.push(node);
            }
            node = walker.nextNode();
        }
        for (const textNode of textNodes) {
            const text = textNode.textContent;
            if (!text) {
                continue;
            }
            const lowerText = text.toLowerCase();
            const hasAnyMatch = keywords.some(kw => kw && lowerText.includes(kw.toLowerCase()));
            if (!hasAnyMatch) {
                continue;
            }
            textNode.replaceWith(buildKeywordHighlightedFragment(text, keywords));
        }
    }

    // 把 text 裡所有（不分大小寫）符合 query 的片段包成 <mark>，其餘仍是純文字節點；
    // 搜尋結果列表跟訊息串裡的關鍵字高亮共用同一份邏輯
    function buildHighlightedFragment(text, query) {
        const fragment = document.createDocumentFragment();
        if (!query) {
            fragment.appendChild(document.createTextNode(text));
            return fragment;
        }

        const lowerText = text.toLowerCase();
        const lowerQuery = query.toLowerCase();
        let cursor = 0;
        let index = lowerText.indexOf(lowerQuery, cursor);
        while (index !== -1) {
            if (index > cursor) {
                fragment.appendChild(document.createTextNode(text.slice(cursor, index)));
            }
            const mark = document.createElement('mark');
            mark.className = 'search-highlight';
            mark.textContent = text.slice(index, index + query.length);
            fragment.appendChild(mark);
            cursor = index + query.length;
            index = lowerText.indexOf(lowerQuery, cursor);
        }
        if (cursor < text.length) {
            fragment.appendChild(document.createTextNode(text.slice(cursor)));
        }
        return fragment;
    }

    // 跳轉到搜尋結果後，把目前渲染出來的訊息串裡符合搜尋關鍵字的文字節點換成搜尋標記
    // （只處理純文字節點、跳過 <a> 連結內部，標記所有符合之處）
    function highlightQueryInMessageList(query) {
        if (!query) {
            return;
        }
        const lowerQuery = query.toLowerCase();
        for (const contentEl of els.messageList.querySelectorAll('.bubble > div')) {
            const walker = document.createTreeWalker(contentEl, NodeFilter.SHOW_TEXT);
            const textNodes = [];
            let node = walker.nextNode();
            while (node) {
                if (!node.parentElement?.closest('a')) {
                    textNodes.push(node);
                }
                node = walker.nextNode();
            }
            for (const textNode of textNodes) {
                const text = textNode.textContent;
                if (!text.toLowerCase().includes(lowerQuery)) {
                    continue;
                }
                textNode.replaceWith(buildHighlightedFragment(text, query));
            }
        }
    }

    function buildReadyContentNode(messageType, contentId, fileName) {
        const url = `api/messages/${contentId}/content`;

        if (messageType === 'sticker') {
            const img = document.createElement('img');
            img.className = 'msg-sticker';
            img.loading = 'lazy';
            img.alt = '(貼圖)';
            img.src = url;
            img.addEventListener('error', () => {
                img.replaceWith(buildStickerFallbackNode({ text: '(貼圖)' }));
            }, { once: true });
            return img;
        }

        if (messageType === 'image') {
            const img = document.createElement('img');
            img.className = 'msg-image';
            img.loading = 'lazy';
            img.src = url;
            img.alt = '圖片';
            img.addEventListener('click', () => openImageModal(url));
            return img;
        }
        if (messageType === 'video') {
            const video = document.createElement('video');
            video.className = 'msg-video';
            video.controls = true;
            video.preload = 'none';
            video.src = url;
            return video;
        }
        if (messageType === 'audio') {
            const audio = document.createElement('audio');
            audio.className = 'msg-audio';
            audio.controls = true;
            audio.preload = 'none';
            audio.src = url;
            return audio;
        }
        if (messageType === 'file') {
            const wrap = document.createElement('div');
            wrap.className = 'msg-file';
            const icon = document.createElement('span');
            icon.textContent = '📄';
            wrap.appendChild(icon);
            const link = document.createElement('a');
            link.href = url;
            link.textContent = fileName || '下載檔案';
            link.target = '_blank';
            link.rel = 'noopener';
            wrap.appendChild(link);
            return wrap;
        }

        const fallback = document.createElement('div');
        fallback.textContent = '（不支援的訊息類型）';
        return fallback;
    }

    // Downloading（已被某個 worker 認領、正在寫入 blob，見 DbContentWorkSource.CompleteAsync）
    // 對使用者來說跟 Pending 是同一件事：都還沒抓完，只是 Pending 還沒開始、Downloading
    // 已經在做了，畫面上沒有必要區分，都顯示同一個「內容抓取中…」節點並繼續輪詢
    function isDownloadInProgress(downloadStatus) {
        return downloadStatus === 'Pending' || downloadStatus === 'Downloading';
    }

    function buildPendingNode(contentId, messageType, fileName) {
        const wrap = document.createElement('div');
        wrap.className = 'msg-pending';
        wrap.dataset.contentId = String(contentId);
        wrap.dataset.messageType = messageType;
        wrap.dataset.fileName = fileName || '';

        const spinner = document.createElement('span');
        spinner.className = 'spinner-border spinner-border-sm';
        spinner.setAttribute('role', 'status');
        wrap.appendChild(spinner);

        const label = document.createElement('span');
        label.textContent = '內容抓取中…';
        wrap.appendChild(label);

        return wrap;
    }

    function buildFailedNode() {
        const wrap = document.createElement('div');
        wrap.className = 'msg-failed';
        wrap.textContent = '⚠ 內容抓取失敗';
        return wrap;
    }

    function buildStickerFallbackNode(message) {
        const div = document.createElement('div');
        div.textContent = message.text ?? '(貼圖)';
        return div;
    }

    // 改版前收到的貼圖沒有 stickerId（LINE 不提供舊訊息回溯查詢），一律走文字 fallback；
    // 有 ID 的話載入 LINE 公開貼圖 CDN，圖片本身失敗（例如該貼圖已下架）也 fallback 回文字
    function buildStickerNode(message) {
        if (!message.stickerId) {
            return buildStickerFallbackNode(message);
        }

        const content = message.content;
        if (!content) {
            return buildStickerFallbackNode(message);
        }

        if (isDownloadInProgress(content.downloadStatus)) {
            return buildPendingNode(content.id, message.messageType, '');
        }
        if (content.downloadStatus === 'Failed') {
            return buildStickerFallbackNode(message);
        }

        return buildReadyContentNode(message.messageType, content.id, '');
    }

    function buildContentNode(message) {
        const type = message.messageType;

        const placeholder = rulesApi.unsentMediaPlaceholder(message);
        if (placeholder) {
            // 用 span 而不是 div：搜尋上色只掃 .bubble > div，占位文字不是訊息內容
            const span = document.createElement('span');
            span.className = 'msg-unsent-placeholder';
            span.textContent = placeholder;
            return span;
        }

        if (type === 'text') {
            const div = document.createElement('div');
            appendLinkifiedText(div, message.text ?? '');
            const matched = matchedHighlightKeywords(message);
            if (matched.length > 0) {
                applyHighlightKeywordsToContainer(div, matched);
            }
            return div;
        }
        if (type === 'sticker') {
            return buildStickerNode(message);
        }

        const content = message.content;
        if (!content) {
            const div = document.createElement('div');
            div.textContent = message.text ?? '';
            return div;
        }

        if (isDownloadInProgress(content.downloadStatus)) {
            return buildPendingNode(content.id, type, content.fileName);
        }
        if (content.downloadStatus === 'Failed') {
            return buildFailedNode();
        }
        return buildReadyContentNode(type, content.id, content.fileName);
    }

    // 跟隨模式下把底部釘住。ResizeObserver 是主要機制，但它的回呼要等一個繪製框架——
    // 分頁被瀏覽器節流時（背景分頁、某些嵌入式檢視）不會觸發，媒體載入完成撐高列表就漏接了。
    // 媒體元素的 load／loadedmetadata 事件不受繪製節流影響，兩條路徑並用才涵蓋得完整。
    function repinToBottomIfFollowing() {
        if (!state.following || state.historicalView) {
            return;
        }
        if (state.autoScrolling) {
            // 平滑捲動途中內容又長高：只重新瞄準新的底部，**不重設**保護期。
            // 走 scrollToBottom(true) 會重新計時 1 秒，多張圖片陸續載入時保護期被無限延長，
            // 使用者這段期間往上捲會被忽略、再被下一次補捲拉回底部，形同捲不上去。
            // 代價：媒體載入拖過 1 秒時，逾時校正可能在動畫飛行中判成「不在底部」，
            // 跟隨會短暫關掉、箭頭鈕閃一下，動畫抵達底部後由 scroll 事件自癒
            els.messageList.scrollTo({ top: els.messageList.scrollHeight, behavior: 'smooth' });
            return;
        }
        // 不在平滑捲動期間就直接瞬跳，免得每張圖片載入完都放一次動畫
        scrollToBottom(false);
    }

    // 對容器內的媒體元素掛一次性的載入事件；error 也要掛，載入失敗同樣會改變高度
    // （fallback 內容取代原本的佔位），不掛的話失敗那一則就會把畫面卡在半空中
    function watchMediaForRepin(container) {
        for (const media of container.querySelectorAll('img, video, audio')) {
            if (media.dataset.repinBound === '1') {
                continue;
            }
            media.dataset.repinBound = '1';
            const done = () => repinToBottomIfFollowing();
            media.addEventListener('load', done, { once: true });
            media.addEventListener('error', done, { once: true });
            if (media.tagName !== 'IMG') {
                media.addEventListener('loadedmetadata', done, { once: true });
            }
        }
    }

    // === 收回與編輯的狀態呈現 ===

    /// 狀態標記的位置與 class 只在這裡決定；可重複呼叫
    function applyMessageStatus(container, message) {
        container.classList.toggle('unsent', Boolean(message.isUnsent));
        let marker = container.querySelector(':scope > .msg-status');
        const label = rulesApi.messageStatusLabel(message);
        if (!label) {
            marker?.remove();
            return;
        }
        if (!marker) {
            marker = createStatusMarker('');
            container.appendChild(marker);
        }
        marker.textContent = label;
    }

    function createStatusMarker(label) {
        const marker = document.createElement('span');
        marker.className = 'msg-status';
        marker.textContent = label;
        return marker;
    }

    /// 側欄預覽與搜尋摘要：原文與標記分成兩個元素，過長時只截原文
    function fillUnsentPreview(container, content) {
        container.classList.add('unsent-preview');
        const text = document.createElement('span');
        text.className = 'unsent-preview-text';
        text.appendChild(content);
        container.appendChild(text);
        container.appendChild(createStatusMarker(rulesApi.messageStatusLabel({ isUnsent: true })));
    }

    function buildSenderName(message) {
        const name = document.createElement('div');
        name.className = 'message-sender-name';
        name.textContent = message.displayName;
        if (message.userId) {
            name.title = message.userId;
        }
        return name;
    }

    function createMessageRow(message, showAvatarAndName) {
        const row = document.createElement('div');
        row.className = 'message-row' + (showAvatarAndName ? ' show-avatar' : '');
        row.dataset.messageId = String(message.id);
        if (message.userId) {
            row.dataset.userId = message.userId;
        }

        const avatar = buildAvatarElement('', {
            pictureUrl: message.pictureUrl,
            iconKey: message.avatarIcon,
            colorSeed: message.userId || message.displayName || '?'
        });
        avatar.title = message.userId ? `${message.displayName}（${message.userId}）` : message.displayName;

        if (message.userId) {
            avatar.dataset.userId = message.userId;
            const consumeAvatarClick = attachContextMenuTriggers(
                avatar, (e) => showAvatarContextMenu(e, message));
            avatar.addEventListener('click', (e) => {
                if (consumeAvatarClick()) {
                    e.preventDefault();
                    e.stopPropagation();
                }
            });
        }

        row.appendChild(avatar);

        const group = document.createElement('div');
        group.className = 'message-group';

        if (showAvatarAndName) {
            group.appendChild(buildSenderName(message));
        }

        const isHigh = isHighlighted(message);
        const bubble = document.createElement('div');
        bubble.className = 'bubble'
            + (message.messageType === 'sticker' ? ' sticker' : '')
            + (showAvatarAndName ? ' has-tail' : '')
            + (isHigh ? ' highlighted' : '');
        bubble.appendChild(buildContentNode(message));
        applyMessageStatus(bubble, message);

        // LINE 的時間戳貼在泡泡外側，不是泡泡裡面
        const time = document.createElement('span');
        time.className = 'msg-time';
        time.textContent = formatTime(message.eventTimestamp);

        const bubbleRow = document.createElement('div');
        bubbleRow.className = 'bubble-row';
        bubbleRow.appendChild(bubble);
        bubbleRow.appendChild(time);

        group.appendChild(bubbleRow);
        row.appendChild(group);

        if (message.content && isDownloadInProgress(message.content.downloadStatus)) {
            state.pendingContentIds.add(message.content.id);
        }

        watchMediaForRepin(row);

        return row;
    }

    /// 合併列：不掛 .message-row。高亮重算、搜尋上色、Pending 內容更新、進場動畫都以
    /// .message-row 逐列處理且只認單一 data-message-id，掛上去會被那些迴圈誤處理
    function createMergedRow(op) {
        const row = document.createElement('button');
        row.type = 'button';
        row.className = 'merged-row';
        row.dataset.mergeKeyword = op.keyword;
        row.dataset.dateKey = op.dateKey;
        fillMergedRow(row, op);

        row.title = '點擊展開';
        row.addEventListener('click', () => openMergedModal(row.mergedOp));
        return row;
    }

    /// 合併列的內容。建立與收回／編輯後的更新共用；op 掛在列上，點開時才拿得到目前的成員
    function fillMergedRow(row, op) {
        row.mergedOp = op;
        row.dataset.messageIds = op.messages.map(m => m.id).join(',');
        row.textContent = '';

        // 任一成員命中高亮，整列就發光——不然被合併起來的重要訊息會失去提示
        row.classList.toggle('highlighted', op.messages.some(m => isHighlighted(m)));

        const keywordEl = document.createElement('span');
        keywordEl.className = 'merged-keyword';
        keywordEl.textContent = op.keyword;
        row.appendChild(keywordEl);

        const countEl = document.createElement('span');
        countEl.className = 'merged-count';
        countEl.textContent = `${op.messages.length} 則`;
        row.appendChild(countEl);

        const unsentLabel = rulesApi.mergedUnsentLabel(op.messages);
        if (unsentLabel) {
            row.appendChild(createStatusMarker(unsentLabel));
        }

        const names = [];
        for (const m of op.messages) {
            if (m.displayName && !names.includes(m.displayName)) {
                names.push(m.displayName);
            }
        }
        const namesEl = document.createElement('span');
        namesEl.className = 'merged-names';
        namesEl.textContent = names.length > 3
            ? `${names.slice(0, 3).join('、')} 等 ${names.length} 人`
            : names.join('、');
        row.appendChild(namesEl);

        const timeEl = document.createElement('span');
        timeEl.className = 'msg-time';
        timeEl.textContent = formatTime(op.messages[op.messages.length - 1].eventTimestamp);
        row.appendChild(timeEl);
    }

    /// 展開合併列：並排顯示，一次盡量多則，方便逐則確認
    function openMergedModal(op) {
        els.mergedModalTitle.textContent = `${op.keyword}（${op.messages.length} 則）`;
        els.mergedModalBody.innerHTML = '';

        for (const message of op.messages) {
            const card = document.createElement('div');
            card.className = 'merged-card';
            if (isHighlighted(message)) {
                card.classList.add('highlighted');
            }
            // 搜尋跳轉的目標若落在合併列裡，開啟時標出來是哪一則
            if (state.mergedModalFocusId != null && message.id === state.mergedModalFocusId) {
                card.classList.add('focused');
            }

            const head = document.createElement('div');
            head.className = 'merged-card-head';
            head.appendChild(buildAvatarElement('merged-card-avatar', {
                pictureUrl: message.pictureUrl,
                iconKey: message.avatarIcon,
                colorSeed: message.userId || message.displayName || '?'
            }));
            const name = document.createElement('span');
            name.className = 'merged-card-name';
            name.textContent = message.displayName;
            head.appendChild(name);
            const time = document.createElement('span');
            time.className = 'merged-card-time';
            time.textContent = formatTime(message.eventTimestamp);
            head.appendChild(time);
            card.appendChild(head);

            // 內文沿用一般訊息的組裝：連結、關鍵字上色、XSS 防護全部繼承
            const body = document.createElement('div');
            body.className = 'merged-card-body';
            body.appendChild(buildContentNode(message));
            applyMessageStatus(body, message);
            card.appendChild(body);

            els.mergedModalBody.appendChild(card);
        }

        state.mergedModalFocusId = null;
        bootstrap.Modal.getOrCreateInstance(els.mergedModal).show();
    }

    // 只觀察往下接進來的列。prepend 進來的是「載入更早」的舊訊息，使用者正停在上面讀，
    // 那些列的圖片載入撐高時把畫面拉到底會直接毀掉閱讀位置（訊息少到撐不滿視窗時
    // isNearBottom 恆為真、following 也恆為真，一按載入更早就會被拉走）
    function observeRowForRepin(row) {
        if (messageResizeObserver) {
            messageResizeObserver.observe(row);
        }
    }

    function cacheMessage(message) {
        state.messagesCache.set(message.id, message);
        if (message.userId && message.profileResolved === false) {
            state.pendingMemberIds.add(message.userId);
        }
    }

    /// 把 rules.js 算出來的操作序列變成 DOM。append 與 prepend 共用，
    /// 差別只在把節點放進 list 還是 fragment
    function renderOperations(operations, container, animate) {
        for (const op of operations) {
            if (op.type === 'separator') {
                container.appendChild(createDateSeparator(op.message.eventTimestamp));
                continue;
            }
            const row = op.type === 'group'
                ? createMergedRow(op)
                : createMessageRow(op.message, op.showAvatarAndName);
            if (animate) {
                row.classList.add('message-enter');
            }
            container.appendChild(row);
        }
    }

    function appendMessages(messages, animate) {
        const list = els.messageList;
        for (const message of messages) {
            cacheMessage(message);
        }

        // 尾端那一組合併列可能還會被下一批接上去，所以它先留在 tail 裡不渲染；
        // 這裡把上一次留下的那一組先從畫面上撤掉，等這一批算完再重新畫（見 state.appendTail）
        removeTrailingPendingGroup();

        const planned = rulesApi.planMessageRows(state.rules, messages, state.groupId, state.appendTail);
        renderOperations(planned.operations, list, animate);

        renderTail(planned.tail, animate);
    }

    /// 尾端那一組（可能只有一則、也可能是還在累積的合併列）先畫出來，
    /// 下一批進來時會先撤掉再重畫，使用者看到的是計數持續累加
    function renderTail(tail, animate) {
        const list = els.messageList;
        const flushed = rulesApi.flushTail(tail);
        state.appendTail = tail;
        state.trailingPendingCount = flushed.operations.length;
        renderOperations(flushed.operations, list, animate);

        // 只觀察往下接進來的列（見 observeRowForRepin 的說明）
        for (const row of list.querySelectorAll('.message-row:not([data-repin-observed]), .merged-row:not([data-repin-observed])')) {
            row.dataset.repinObserved = '1';
            observeRowForRepin(row);
        }
    }

    /// 撤掉「尾端還在累積」的那幾列，讓下一批能重畫成更新後的樣子
    function removeTrailingPendingGroup() {
        const count = state.trailingPendingCount ?? 0;
        for (let i = 0; i < count; i++) {
            els.messageList.lastElementChild?.remove();
        }
        state.trailingPendingCount = 0;
    }

    function prependMessages(messages) {
        const list = els.messageList;
        // 截斷提示只屬於「目前視窗的最頂端」；往前加載之後它就不再是最頂端了，先摘掉。
        // 不摘的話 notice 會被壓在新插入的舊訊息下面（語意變成對話中間有缺口），
        // 而且下面用 firstChild.dataset.dateKey 做的日期分隔線去重會因為 notice 沒有
        // dateKey 而整段失效，接縫處會冒出兩條同一天的分隔線。
        list.querySelector(':scope > .truncated-notice')?.remove();

        const previousScrollHeight = list.scrollHeight;
        const previousScrollTop = list.scrollTop;
        // 銜接處判斷用：往前加載的這批訊息接上既有清單頂端時，如果兩邊同一天，
        // 既有清單頂端那個日期分隔線就是多的（新批次結尾也會插一個同一天的）
        const previousFirstChild = list.firstChild;
        const previousFirstDateKey = previousFirstChild instanceof HTMLElement
            ? previousFirstChild.dataset.dateKey ?? null
            : null;

        const fragment = document.createDocumentFragment();
        for (const message of messages) {
            cacheMessage(message);
        }

        const planned = rulesApi.planMessageRows(state.rules, messages, state.groupId, null);
        renderOperations(planned.operations, fragment, false);
        // prepend 的尾端要立刻結算：它接的是「既有清單的頂端」，不是還會再進來的新訊息
        const flushed = rulesApi.flushTail(planned.tail);
        renderOperations(flushed.operations, fragment, false);
        const lastDateKey = planned.tail.dateKey;

        list.insertBefore(fragment, list.firstChild);

        if (previousFirstDateKey !== null && lastDateKey === previousFirstDateKey) {
            previousFirstChild.remove();
        }

        list.scrollTop = previousScrollTop + (list.scrollHeight - previousScrollHeight);
    }

    function updateContentNode(status) {
        // 快取物件要跟著更新：之後收回時靠它判斷內容是否已經下載完
        const message = [...state.messagesCache.values()].find(m => m.content?.id === status.contentId);
        if (message) {
            message.content.downloadStatus = status.downloadStatus;
        }

        const pendingEl = els.messageList.querySelector(`.msg-pending[data-content-id="${status.contentId}"]`);
        if (!pendingEl) {
            // 抓取途中被收回的已換成占位文字；LINE 仍可能把內容傳完，這時要換成媒體
            const unsentRow = message?.isUnsent && findMessageRow(message.id);
            if (unsentRow) {
                keepReadingPosition(() => updateMessageRow(unsentRow, message, false, true));
            }
            return;
        }
        let replacement;
        if (status.downloadStatus === 'Completed') {
            replacement = buildReadyContentNode(
                pendingEl.dataset.messageType, status.contentId, pendingEl.dataset.fileName);
        } else if (message?.isUnsent) {
            replacement = buildContentNode(message);
        } else {
            replacement = pendingEl.dataset.messageType === 'sticker'
                ? buildStickerFallbackNode({ text: '(貼圖)' })
                : buildFailedNode();
        }
        pendingEl.replaceWith(replacement);

        // 「內容抓取中…」換成真實媒體是非同步撐高列表的另一條路徑：
        // 換上去的當下高度還是佔位值，圖片解碼完才會長高，同樣要補捲
        if (replacement instanceof Element) {
            watchMediaForRepin(replacement);
            if (replacement.matches('img, video, audio')) {
                watchMediaForRepin(replacement.parentElement ?? replacement);
            }
        }
        repinToBottomIfFollowing();
    }

    // === 收回與編輯的即時更新 ===

    function applyChangedMessage(incoming) {
        const message = state.messagesCache.get(incoming.id);
        if (!message) {
            return;
        }
        // 後端每輪會重送最後一筆，畫面相關欄位沒變就不能動 DOM，否則選取的文字與播放中的媒體會閃動
        const textChanged = message.text !== incoming.text;
        const contentChanged = message.isUnsent !== incoming.isUnsent
            || message.content?.downloadStatus !== incoming.content?.downloadStatus;
        const changed = textChanged || contentChanged || message.isEdited !== incoming.isEdited;
        Object.assign(message, incoming);
        if (!changed) {
            return;
        }

        if (message.content) {
            if (isDownloadInProgress(message.content.downloadStatus)) {
                state.pendingContentIds.add(message.content.id);
            } else {
                state.pendingContentIds.delete(message.content.id);
            }
        }

        if (textChanged) {
            releaseStaleTail(message.userId);
        }

        keepReadingPosition(() => {
            const row = findMessageRow(message.id);
            if (row) {
                updateMessageRow(row, message, textChanged, contentChanged);
                return;
            }
            const merged = findMergedRow(message.id);
            if (merged) {
                fillMergedRow(merged, merged.mergedOp);
            }
        });
    }

    /// 尾端只剩一則且已不命中合併關鍵字時放掉暫存，否則下一則命中的訊息會把它併進合併列而看不到內容。
    /// 畫面上那一列本來就是一般列，留著不動
    function releaseStaleTail(senderId) {
        const tail = state.appendTail;
        if (tail?.groupMessages.length !== 1
            || rulesApi.mergeKeywordOf(state.rules, tail.groupMessages[0], state.groupId) === tail.mergeKeyword) {
            return;
        }
        state.appendTail = { ...tail, senderId, mergeKeyword: null, groupMessages: [] };
        state.trailingPendingCount = 0;
    }

    function updateMessageRow(row, message, textChanged, contentChanged) {
        const bubble = row.querySelector('.bubble');
        const contentNode = bubble.firstElementChild;
        // 已經顯示的媒體不重建也不搬動，否則播放中的影片會中斷
        const rebuild = message.messageType === 'text'
            ? textChanged
            : contentChanged && !contentNode.matches('img, video, audio, .msg-file');
        if (rebuild) {
            contentNode.replaceWith(buildContentNode(message));
            watchMediaForRepin(bubble);
        }
        applyMessageStatus(bubble, message);
        bubble.classList.toggle('highlighted', isHighlighted(message));
    }

    function removeChangedMessage(messageId) {
        const message = state.messagesCache.get(messageId);
        if (!message) {
            return;
        }
        state.messagesCache.delete(messageId);
        if (message.content) {
            state.pendingContentIds.delete(message.content.id);
        }

        keepReadingPosition(() => {
            removeFromList(messageId);
            removeEmptyDateSeparators();
        });
    }

    function removeFromList(messageId) {
        // 尾端那一組下次會照接續狀態重畫，只刪畫面上的列會被畫回來
        if (state.appendTail?.groupMessages.some(m => m.id === messageId)) {
            removeTrailingPendingGroup();
            renderTail(rulesApi.removeFromTail(state.appendTail, messageId), false);
            releaseStaleTail(null);
            return;
        }
        const merged = findMergedRow(messageId);
        if (merged) {
            removeFromMergedRow(merged, messageId);
            return;
        }
        removeMessageRow(messageId);
    }

    function removeEmptyDateSeparators() {
        for (const separator of els.messageList.querySelectorAll(':scope > .date-separator')) {
            const next = separator.nextElementSibling;
            if (next && !next.classList.contains('date-separator')) {
                continue;
            }
            // 拿掉最後一條時接續狀態也要忘掉日期，否則同一天的下一則不會長出分隔線
            if (!next && state.appendTail) {
                state.appendTail = { ...state.appendTail, dateKey: null };
            }
            separator.remove();
        }
    }

    function findMessageRow(messageId) {
        return els.messageList.querySelector(`.message-row[data-message-id="${messageId}"]`);
    }

    function findMergedRow(messageId) {
        return [...els.messageList.querySelectorAll('.merged-row')]
            .find(row => row.mergedOp.messages.some(m => m.id === messageId));
    }

    function removeFromMergedRow(row, messageId) {
        const messages = row.mergedOp.messages.filter(m => m.id !== messageId);
        if (messages.length >= 2) {
            fillMergedRow(row, { ...row.mergedOp, messages });
        } else if (messages.length === 1) {
            const single = createMessageRow(messages[0], true);
            row.replaceWith(single);
            if (row.dataset.repinObserved) {
                single.dataset.repinObserved = '1';
                observeRowForRepin(single);
            }
        } else {
            row.remove();
        }
    }

    function removeMessageRow(messageId) {
        const row = findMessageRow(messageId);
        if (!row) {
            return;
        }
        const next = row.nextElementSibling;
        if (row.classList.contains('show-avatar')
            && next?.classList.contains('message-row') && !next.classList.contains('show-avatar')) {
            showRowSender(next);
        }
        row.remove();
        if (state.appendTail) {
            state.appendTail = { ...state.appendTail, senderId: null };
        }
    }

    /// 讓連續訊息就地變成帶頭貼與名稱的第一則；不重建整列，裡面的媒體才不會中斷
    function showRowSender(row) {
        const message = state.messagesCache.get(Number(row.dataset.messageId));
        if (!message) {
            return;
        }
        row.classList.add('show-avatar');
        row.querySelector('.message-group').prepend(buildSenderName(message));
        row.querySelector('.bubble').classList.add('has-tail');
    }

    /// 就地改動既有列時用：跟隨中維持置底，否則讓正在讀的那一列停在原位。
    /// 自行校正時要關掉瀏覽器的 scroll anchoring，兩者並存會校正兩次
    function keepReadingPosition(mutate) {
        if (state.following && !state.historicalView) {
            mutate();
            repinToBottomIfFollowing();
            return;
        }
        const list = els.messageList;
        list.style.overflowAnchor = 'none';
        const listTop = list.getBoundingClientRect().top;
        // 記下所有可見起點之後的元素：最上面那個可能正好被移除或換掉
        const anchors = [...list.children]
            .map(el => ({ el, rect: el.getBoundingClientRect() }))
            .filter(a => a.rect.bottom > listTop);
        mutate();
        const anchor = anchors.find(a => a.el.isConnected);
        if (anchor) {
            list.scrollTop += anchor.el.getBoundingClientRect().top - anchor.rect.top;
        }
        list.style.overflowAnchor = '';
    }

    // === 圖片燈箱：預設縮到符合版面，點擊在「符合版面／原尺寸」間切換 ===

    function openImageModal(url) {
        const img = els.imageModalImg;
        img.classList.remove('original-size', 'no-zoom');
        els.imageModalBody.classList.remove('zoomed');

        // 圖片本身比視窗小的話「原尺寸」跟「符合版面」看起來一樣，沒有東西可以放大，
        // 游標不該做出可點擊的暗示；函式本身是純粹重算，重複呼叫沒有副作用
        const applyZoomGuard = () => {
            const fitsAlready = img.naturalWidth <= els.imageModalBody.clientWidth
                && img.naturalHeight <= els.imageModalBody.clientHeight;
            img.classList.toggle('no-zoom', fitsAlready);
        };

        img.onload = applyZoomGuard;
        img.src = url;
        // 一定要先 show() 讓 modal 進入版面，modal-body 的 clientWidth/Height 才量得到正確值；
        // 這裡量到的還是隱藏狀態的 0×0，fitsAlready 永遠算不出來
        bootstrap.Modal.getOrCreateInstance(els.imageModal).show();

        // 連續開啟「同一張」圖片時 src 沒變，不同瀏覽器對這種情況下 onload/complete/decode()
        // 該不該再觸發一次的語意實測並不一致，三種訊號一起掛，哪個先來就套用，比賭中某一個更穩
        img.decode().then(applyZoomGuard).catch(() => {});
        requestAnimationFrame(() => requestAnimationFrame(applyZoomGuard));
    }

    function toggleImageZoom() {
        const img = els.imageModalImg;
        if (img.classList.contains('no-zoom')) {
            return;
        }
        const zoomed = img.classList.toggle('original-size');
        els.imageModalBody.classList.toggle('zoomed', zoomed);
    }

    // === 置底跟隨 ===

    let autoScrollTimer = null;
    let messageResizeObserver = null;

    function stopAutoScroll() {
        state.autoScrolling = false;
        if (autoScrollTimer !== null) {
            clearTimeout(autoScrollTimer);
            autoScrollTimer = null;
        }
    }

    function startAutoScroll() {
        stopAutoScroll();
        state.autoScrolling = true;
        autoScrollTimer = setTimeout(() => {
            stopAutoScroll();
            const near = isNearBottom();
            if (near !== state.following) {
                setFollowing(near);
            }
        }, 1000);
    }

    function isNearBottom() {
        const list = els.messageList;
        return list.scrollHeight - list.scrollTop - list.clientHeight < NEAR_BOTTOM_THRESHOLD_PX;
    }

    function isNearTop() {
        return els.messageList.scrollTop < NEAR_TOP_THRESHOLD_PX;
    }

    function scrollToBottom(smooth) {
        if (smooth) {
            startAutoScroll();
        } else {
            stopAutoScroll();
        }
        els.messageList.scrollTo({ top: els.messageList.scrollHeight, behavior: smooth ? 'smooth' : 'auto' });
    }

    function updateFollowUi() {
        // 歷史檢視期間浮動鈕讓位給 historical-banner 的「回到最新」，兩個「回到最新」入口同時
        // 出現會讓人搞不清楚差別
        els.scrollBottomBtn.classList.toggle('d-none', state.following || state.historicalView);
        els.unreadBadge.classList.toggle('d-none', state.unreadCount === 0);
        els.unreadBadge.textContent = String(state.unreadCount);
    }

    function updateHistoricalBanner() {
        els.historicalBanner.classList.toggle('d-none', !state.historicalView);
    }

    function setFollowing(following) {
        state.following = following;
        if (following) {
            state.unreadCount = 0;
        }
        updateFollowUi();
    }

    // === 側欄：群組列表與全螢幕群組橫列 ===

    // 取得群組未讀 badge 文字。規則：unreadCount > 0 且不是目前群組才顯示，超過 99 顯示 99+
    function getUnreadBadgeText(group, currentGroupId = state.groupId) {
        if (!group || !(group.unreadCount > 0) || group.groupId === currentGroupId) {
            return null;
        }
        return group.unreadCount > 99 ? '99+' : String(group.unreadCount);
    }

    function renderFullscreenGroupBar() {
        if (!els.fullscreenGroupBar) {
            return;
        }
        els.fullscreenGroupBar.innerHTML = '';
        for (const group of state.groups) {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'fullscreen-group-item' + (group.groupId === state.groupId ? ' active' : '');
            btn.dataset.groupId = group.groupId;
            btn.title = group.displayName;
            btn.setAttribute('aria-label', group.displayName);

            const avatar = buildAvatarElement('fullscreen-group-avatar', {
                pictureUrl: group.pictureUrl,
                iconKey: 'group',
                isGroup: true
            });
            btn.appendChild(avatar);

            const badgeText = getUnreadBadgeText(group, state.groupId);
            if (badgeText) {
                const badge = document.createElement('span');
                badge.className = 'fullscreen-group-badge';
                badge.textContent = badgeText;
                btn.appendChild(badge);
            }

            btn.addEventListener('click', () => {
                selectGroup(group.groupId);
            });

            els.fullscreenGroupBar.appendChild(btn);
        }
    }

    function renderGroupList(filterText) {
        const filter = (filterText || '').trim().toLowerCase();
        const groups = filter
            ? state.groups.filter(g => g.displayName.toLowerCase().includes(filter))
            : state.groups;

        els.groupList.innerHTML = '';

        if (state.groups.length === 0) {
            const empty = document.createElement('div');
            empty.className = 'group-list-empty';
            empty.textContent = '尚無群組資料';
            els.groupList.appendChild(empty);
            syncFullscreenGroupBar();
            return;
        }

        if (groups.length === 0) {
            const empty = document.createElement('div');
            empty.className = 'group-list-empty';
            empty.textContent = '找不到符合的群組';
            els.groupList.appendChild(empty);
            syncFullscreenGroupBar();
            return;
        }

        for (const group of groups) {
            els.groupList.appendChild(createGroupItem(group));
        }

        syncFullscreenGroupBar();
    }

    // 全螢幕群組列跟著側欄一起重畫，並保留橫向捲動位置（10 秒輪詢會重建整條）。
    // 這裡刻意不套側欄的搜尋過濾——全螢幕時側欄與它的搜尋框都看不到，
    // 過濾結果會變成使用者無從得知也無從解除的隱形狀態
    function syncFullscreenGroupBar() {
        if (!state.fullscreen || !els.fullscreenGroupBar) {
            return;
        }
        const prevScrollLeft = els.fullscreenGroupBar.scrollLeft;
        renderFullscreenGroupBar();
        els.fullscreenGroupBar.scrollLeft = prevScrollLeft;
    }

    function createGroupItem(group) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'group-item' + (group.groupId === state.groupId ? ' active' : '');
        btn.dataset.groupId = group.groupId;

        const avatar = buildAvatarElement('group-avatar', {
            pictureUrl: group.pictureUrl,
            iconKey: 'group',
            isGroup: true
        });
        btn.appendChild(avatar);

        const text = document.createElement('div');
        text.className = 'group-item-text';

        const name = document.createElement('div');
        name.className = 'group-item-name';
        name.textContent = group.displayName;
        text.appendChild(name);

        if (group.lastMessagePreview) {
            const preview = document.createElement('div');
            preview.className = 'group-item-preview';
            if (group.lastMessageIsUnsent) {
                fillUnsentPreview(preview, document.createTextNode(group.lastMessagePreview));
            } else {
                preview.textContent = group.lastMessagePreview;
            }
            text.appendChild(preview);
        }

        btn.appendChild(text);

        // 收合成窄欄時整列文字會隱藏、只剩頭貼，用原生 title 當 tooltip 顯示群組名
        // （自製 tooltip 會被群組列表的 overflow 裁掉）
        btn.title = group.displayName;

        // 右側直欄：上面是最後訊息時間、下面是未讀 badge
        const meta = document.createElement('div');
        meta.className = 'group-item-meta';

        if (group.lastMessageAt) {
            const time = document.createElement('div');
            time.className = 'group-item-time';
            time.textContent = formatListTime(group.lastMessageAt);
            meta.appendChild(time);
        }

        // 正在看的群組視為已讀，不顯示 badge；其餘顯示未讀數，上限 99+
        const badgeText = getUnreadBadgeText(group, state.groupId);
        if (badgeText) {
            const badge = document.createElement('span');
            badge.className = 'group-item-badge';
            badge.textContent = badgeText;
            meta.appendChild(badge);
        }

        btn.appendChild(meta);

        const consumeGroupClick = attachContextMenuTriggers(
            btn, (e) => showGroupContextMenu(e, group));

        btn.addEventListener('click', (e) => {
            if (consumeGroupClick()) {
                e.preventDefault();
                e.stopPropagation();
                return;
            }
            selectGroup(group.groupId);
            els.chatApp.classList.add('mobile-chat-open');
        });

        return btn;
    }

    function updateActiveGroupItem() {
        for (const item of els.groupList.querySelectorAll('.group-item')) {
            const isActive = item.dataset.groupId === state.groupId;
            item.classList.toggle('active', isActive);
            // 選取中的群組不顯示未讀 badge（開啟即已讀），立即把既有 badge 拿掉
            if (isActive) {
                item.querySelector('.group-item-badge')?.remove();
            }
        }
        if (els.fullscreenGroupBar) {
            for (const item of els.fullscreenGroupBar.querySelectorAll('.fullscreen-group-item')) {
                const isActive = item.dataset.groupId === state.groupId;
                item.classList.toggle('active', isActive);
                if (isActive) {
                    item.querySelector('.fullscreen-group-badge')?.remove();
                }
            }
        }
    }

    function updateChatHeader(group) {
        state.chatHeaderData = group ? {
            displayName: group.displayName,
            pictureUrl: group.pictureUrl,
            memberCount: group.memberCount,
            // 後端說名稱與頭貼都還沒定案時，pollPendingProfiles 會用比側欄快的節奏追查這一個群組
            profileResolved: group.profileResolved
        } : null;

        els.chatHeaderAvatar.replaceWith(buildAvatarElement('chat-header-avatar', {
            pictureUrl: group?.pictureUrl,
            iconKey: 'group',
            isGroup: true
        }));
        els.chatHeaderAvatar = els.chatApp.querySelector('.chat-header-avatar');

        els.chatHeaderName.textContent = group?.displayName ?? '選擇一個群組';
        els.chatHeaderMembers.textContent = group && group.memberCount > 0 ? `(${group.memberCount})` : '';
    }

    function hasHeaderChanged(group) {
        if (!state.chatHeaderData) {
            return true;
        }
        return state.chatHeaderData.displayName !== group.displayName ||
               state.chatHeaderData.pictureUrl !== group.pictureUrl ||
               state.chatHeaderData.memberCount !== group.memberCount ||
               // 也要看解析旗標：頭貼從「還沒抓到」變成「試過但拿不到」時前三個欄位都不會動，
               // 漏掉這條的話 pollPendingProfiles 會一直以為還沒解析完而白查到次數用盡
               state.chatHeaderData.profileResolved !== group.profileResolved;
    }

    // === 訊息搜尋 ===

    const SEARCH_DEBOUNCE_MS = 300;
    let searchDebounceTimer = null;

    function openSearchPanel() {
        els.searchPanel.classList.remove('d-none');
        els.searchInput.focus();
    }

    function closeSearchPanel() {
        els.searchPanel.classList.add('d-none');
        els.searchInput.value = '';
        els.searchResults.innerHTML = '';
        // 讓還在飛的搜尋回應回來時發現對不上而被丟棄，不會在關閉後突然補畫結果
        state.searchRequestToken++;
    }

    function scheduleSearch() {
        clearTimeout(searchDebounceTimer);
        searchDebounceTimer = setTimeout(runSearch, SEARCH_DEBOUNCE_MS);
    }

    async function runSearch() {
        const query = els.searchInput.value.trim();
        if (!query) {
            els.searchResults.innerHTML = '';
            return;
        }

        const token = ++state.searchRequestToken;
        let url = `api/messages/search?q=${encodeURIComponent(query)}`;
        if (state.searchScope === 'group' && state.groupId) {
            url += `&groupId=${encodeURIComponent(state.groupId)}`;
        }

        let response;
        try {
            response = await fetchJson(url);
        } catch {
            return;
        }
        if (token !== state.searchRequestToken) {
            return;
        }
        renderSearchResults(response.results, response.limit, query);
    }

    function renderSearchResults(results, limit, query) {
        els.searchResults.innerHTML = '';

        if (limit) {
            const notice = document.createElement('div');
            notice.className = 'search-encryption-notice';
            let message = `訊息內容已加密，僅搜尋最近 ${limit.windowDays} 天的文字訊息。`;
            if (limit.candidateCapped) {
                message += `已達 ${SEARCH_CANDIDATE_LIMIT} 則候選上限，可指定單一群組縮小範圍。`;
            }
            notice.textContent = message;
            els.searchResults.appendChild(notice);
        }

        if (results.length === 0) {
            const empty = document.createElement('div');
            empty.className = 'search-result-empty';
            empty.textContent = '找不到符合的訊息';
            els.searchResults.appendChild(empty);
            return;
        }

        for (const result of results) {
            els.searchResults.appendChild(createSearchResultItem(result, query));
        }
    }

    function createSearchResultItem(result, query) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'search-result-item';

        const meta = document.createElement('div');
        meta.className = 'search-result-meta';

        const groupLabel = document.createElement('span');
        groupLabel.textContent = result.groupDisplayName;
        meta.appendChild(groupLabel);

        const sep = document.createElement('span');
        sep.textContent = '・';
        meta.appendChild(sep);

        const nameLabel = document.createElement('span');
        nameLabel.className = 'search-result-name';
        nameLabel.appendChild(buildHighlightedFragment(result.displayName, query));
        meta.appendChild(nameLabel);

        const time = document.createElement('span');
        time.className = 'search-result-time';
        time.textContent = formatListTime(result.eventTimestamp);
        meta.appendChild(time);

        btn.appendChild(meta);

        const snippet = document.createElement('div');
        snippet.className = 'search-result-snippet';
        if (result.isUnsent) {
            fillUnsentPreview(snippet, buildHighlightedFragment(result.snippet, query));
        } else {
            snippet.appendChild(buildHighlightedFragment(result.snippet, query));
        }
        btn.appendChild(snippet);

        btn.addEventListener('click', () => jumpToSearchResult(result, query));
        return btn;
    }

    async function jumpToSearchResult(result, query) {
        stopAutoScroll();
        const token = ++state.requestToken;

        if (result.groupId !== state.groupId) {
            state.groupId = result.groupId;
            updateActiveGroupItem();
            updateChatHeader(state.groups.find(g => g.groupId === result.groupId));
            els.chatApp.classList.add('mobile-chat-open');
        }

        state.oldestId = null;
        state.windowNewestId = null;
        state.hasMoreOlder = false;
        state.historicalView = true;
        state.noMoreNewer = false;
        state.noMoreNewerAt = null;
        updateHistoricalBanner();
        updateLoadNewerButton();
        setFollowing(true);
        clearMessageList();
        updateLoadMoreButton();
        closeSearchPanel();

        try {
            const page = await fetchJson(
                `api/groups/${encodeURIComponent(result.groupId)}/messages?aroundId=${result.messageId}&days=${INITIAL_DAYS}`);
            if (token !== state.requestToken) {
                return;
            }
            appendMessages(page.messages, false);
            state.changeCursor = page.changeCursor ?? state.changeCursor;
            if (page.truncated) {
                els.messageList.insertBefore(createTruncatedNotice(), els.messageList.firstChild);
            }
            // oldestId 同樣取回應的游標（未過濾集合的最小 Id），與其他路徑一致；
            // windowNewestId 只能取畫面上最後一則——aroundId 屬歷史檢視，回應刻意不帶 latestId
            state.oldestId = page.oldestId ?? state.oldestId;
            if (page.messages.length > 0) {
                state.windowNewestId = page.messages[page.messages.length - 1].id;
            }
            state.hasMoreOlder = page.hasMore;
            updateLoadMoreButton();
            updateLoadNewerButton();
            highlightQueryInMessageList(query);

            // 目標可能被收進合併列裡（那一列沒有 data-message-id，只有一串 data-message-ids）。
            // 這種情況閃爍整個合併列並記下焦點，使用者點開時那張卡片會標出來——
            // 不自動開視窗，跳轉的預期是「看到它在哪」，不是「彈一個對話框」
            let targetRow = els.messageList.querySelector(`[data-message-id="${result.messageId}"]`);
            if (!targetRow) {
                targetRow = [...els.messageList.querySelectorAll('.merged-row')].find(row =>
                    (row.dataset.messageIds || '').split(',').includes(String(result.messageId)));
                if (targetRow) {
                    state.mergedModalFocusId = result.messageId;
                }
            }
            if (targetRow) {
                targetRow.scrollIntoView({ block: 'center' });
                targetRow.classList.add('message-highlight-flash');
                setTimeout(() => targetRow.classList.remove('message-highlight-flash'), 1600);
            }
            setConnectionOk(true);
        } catch {
            if (token === state.requestToken) {
                setConnectionOk(false);
            }
        }
    }

    // === 資料載入 ===

    async function loadGroups() {
        const groups = await fetchJson('api/groups/list', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(readRequestBody())
        });
        state.groups = groups;
        seedReadStateForNewGroups(groups);
        renderGroupList(els.groupSearch.value);

        if (groups.length === 0) {
            state.initialEmpty = true;
            return;
        }

        await selectGroup(groups[0].groupId);
    }

    // loadGroups() 只在頁面載入時跑一次；之後靠這支輪詢讓側欄（新群組/預覽/排序）
    // 定期跟資料庫同步，不然使用者在別的群組發言，側欄要重新整理才會出現。
    // 分頁隱藏時跳過，省掉背景分頁的無謂請求
    async function pollGroups() {
        if (document.hidden) {
            return;
        }
        await refreshGroupList();
    }

    // 側欄清單的實際刷新。刪除群組／清空訊息這種「使用者剛按下去」的操作直接呼叫這支，
    // 不能走 pollGroups——那支在分頁被判定為隱藏時會整個跳過，畫面會留著已經不存在的群組
    async function refreshGroupList() {
        if (state.groupsPolling) {
            // 剛好有一次 10 秒輪詢在飛就排隊，等它結束再跑一次。直接 return 會讓
            // 「刪除完成」的刷新被靜默丟掉，已刪除的群組會繼續留在側欄最多 10 秒
            state.groupsRefreshQueued = true;
            return;
        }
        state.groupsPolling = true;
        try {
            const groups = await fetchJson('api/groups/list', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(readRequestBody())
            });
            state.groups = groups;

            // 只有在請求成功回傳後才做判斷：若目前開著的群組不在清單中，代表在別台裝置被刪除或訊息被清空
            if (state.groupId !== null && !groups.some(g => g.groupId === state.groupId)) {
                resetChatPanel();
                showToast('目前的群組已不存在或訊息已被清空');
            } else if (state.groupId !== null) {
                const currentGroup = groups.find(g => g.groupId === state.groupId);
                if (currentGroup && hasHeaderChanged(currentGroup)) {
                    updateChatHeader(currentGroup);
                }
            }

            // 側欄每 10 秒更新一次；latch 生效後只要該群組的 lastMessageId 真的變了（有新訊息，
            // 或後端把漂移的值修正回來），就解除 latch 讓「載入更新」重新可用。比對的是「值有沒有變」
            // 而不是「有沒有大於 windowNewestId」——漂移情境下後者恆為真，latch 會每 10 秒被解除一次
            // 而失去意義。
            if (state.noMoreNewer) {
                const currentGroup = groups.find(g => g.groupId === state.groupId);
                if (currentGroup && currentGroup.lastMessageId !== state.noMoreNewerAt) {
                    state.noMoreNewer = false;
                    state.noMoreNewerAt = null;
                }
            }
            seedReadStateForNewGroups(groups);

            const previousScrollTop = els.groupList.scrollTop;
            renderGroupList(els.groupSearch.value);
            els.groupList.scrollTop = previousScrollTop;

            if (state.initialEmpty && groups.length > 0) {
                state.initialEmpty = false;
                // 啟動時資料庫還沒有任何群組，之後第一筆訊息進來就自動帶使用者進去，
                // 不必自己重新整理頁面才看得到
                await selectGroup(groups[0].groupId);
            }

            // 有選取群組時，連線狀態由 pollNewer 負責回報；兩條輪詢各自回報
            // 會在「一好一壞」的交錯下讓連線橫幅閃爍。只有還沒選到任何群組
            // （例如空資料庫剛啟動）時，這支輪詢才是唯一對外的請求，需要它來回報
            if (state.groupId === null) {
                setConnectionOk(true);
            }
        } catch {
            if (state.groupId === null) {
                setConnectionOk(false);
            }
        } finally {
            state.groupsPolling = false;
        }

        if (state.groupsRefreshQueued) {
            state.groupsRefreshQueued = false;
            await refreshGroupList();
        }
    }

    async function selectGroup(groupId) {
        stopAutoScroll();
        const token = ++state.requestToken;

        state.groupId = groupId;
        state.oldestId = null;
        state.newestId = null;
        state.windowNewestId = null;
        state.daysWindow = INITIAL_DAYS;
        state.hasMoreOlder = false;
        state.historicalView = false;
        state.noMoreNewer = false;
        state.noMoreNewerAt = null;
        updateHistoricalBanner();
        updateLoadNewerButton();
        setFollowing(true);
        clearMessageList();

        // 一進群組就把已讀基準推到目前已知的最後一則，側欄該群組的未讀 badge 立即清掉，
        // 不必等訊息載入完成或下一輪輪詢
        const selected = state.groups.find(g => g.groupId === groupId);
        if (selected) {
            markGroupRead(groupId, selected.lastMessageId);
        }
        updateActiveGroupItem();
        updateChatHeader(selected);
        updateLoadMoreButton();
        updateLoadNewerButton();

        try {
            const page = await fetchJson(
                `api/groups/${encodeURIComponent(groupId)}/messages?days=${state.daysWindow}`);
            if (token !== state.requestToken) {
                return;
            }
            renderWindow(page);
            setConnectionOk(true);
        } catch {
            if (token === state.requestToken) {
                setConnectionOk(false);
            }
        }
    }

    function clearMessageList() {
        if (messageResizeObserver) {
            messageResizeObserver.disconnect();
        }
        els.messageList.innerHTML = '';
        state.messagesCache.clear();
        state.pendingContentIds.clear();
        state.pendingMemberIds.clear();
        state.memberResolveAttempts.clear();
        // 合併的接續狀態也要歸零，否則換群組後第一批會接到上一個群組的尾巴
        state.appendTail = null;
        state.trailingPendingCount = 0;
        // 換群組就把解析節奏歸零，新群組的名稱／頭貼要從最密的節奏重新追
        state.profilePollTick = 0;
        state.profilePollRound = 0;
        state.groupResolveAttempts = 0;
        state.lastAppendedDateKey = null;
        state.lastAppendedSenderId = null;
        state.changeCursor = null;
    }

    /// 用一次完整的天數視窗查詢結果重繪整個清單（初次載入、以及沒有游標可用時的「載入更早」都走這裡）
    function renderWindow(page) {
        const previousCursor = state.changeCursor;
        clearMessageList();
        state.changeCursor = page.changeCursor ?? previousCursor;
        appendMessages(page.messages, false);
        if (page.truncated) {
            els.messageList.insertBefore(createTruncatedNotice(), els.messageList.firstChild);
        }
        // 游標一律取回應的 oldestId／latestId，不要用「畫面上第一則／最後一則」的 id：
        // 隱藏規則把整批濾光時畫面上一則都沒有，拿不到 id 就推不動游標，
        // 「載入更早」會永遠沒反應、輪詢會每三秒重撈同一批（見後端的游標契約）
        state.oldestId = page.oldestId ?? state.oldestId;
        state.newestId = page.latestId ?? state.newestId;
        // 開著的群組視為已讀（LINE 慣例），把已讀基準推進到目前視窗最後一則
        markGroupRead(state.groupId, state.newestId);
        state.hasMoreOlder = page.hasMore;
        // 先捲到底再判斷膠囊要不要顯示，不然這裡量到的還是捲動前（頂部）的位置，
        // 「沒有更早的訊息」會在捲到底之前閃一下才消失
        scrollToBottom(false);
        updateLoadMoreButton();
    }

    function updateLoadMoreButton() {
        els.loadMoreBtn.disabled = !state.hasMoreOlder;
        els.loadMoreBtn.textContent = state.hasMoreOlder ? '載入更早 7 天' : '沒有更早的訊息';
        // 不論是否有更早訊息，膠囊只在捲到最頂部附近時才顯示
        els.loadMoreBtn.classList.toggle('d-none', !isNearTop());
    }

    function updateLoadNewerButton() {
        els.loadNewerBtn.classList.toggle('d-none', !state.historicalView);
        els.loadNewerBtn.disabled = state.loadingNewer;
    }

    async function loadOlder() {
        if (state.loadingOlder || !state.hasMoreOlder) {
            return;
        }
        const token = state.requestToken;
        // 目前視窗內一則訊息都沒有（但更早還有歷史）時沒有游標可用，改成把天數視窗往前拉並重繪；
        // 否則按鈕看起來可按、按下去卻什麼都不會發生
        const growWindow = state.oldestId == null;
        if (growWindow && state.daysWindow >= MAX_DAYS_WINDOW) {
            state.hasMoreOlder = false;
            updateLoadMoreButton();
            return;
        }

        state.loadingOlder = true;
        els.loadMoreBtn.disabled = true;
        try {
            const url = growWindow
                ? `api/groups/${encodeURIComponent(state.groupId)}/messages?days=${state.daysWindow + LOAD_MORE_DAYS}`
                : `api/groups/${encodeURIComponent(state.groupId)}/messages?beforeId=${state.oldestId}&days=${LOAD_MORE_DAYS}`;
            const page = await fetchJson(url);
            if (token !== state.requestToken) {
                return;
            }

            if (growWindow) {
                state.daysWindow += LOAD_MORE_DAYS;
                renderWindow(page);
            } else {
                if (page.messages.length > 0) {
                    // 這裡不依 page.truncated 重新插入 .truncated-notice 提示：後端在 beforeId 路徑截斷時，
                    // 丟掉的是更久遠的那批訊息，hasMore 仍為 true，下一次按「載入更早」就會接回來，
                    // 中間並無缺口，不需要（也不應該）在此處提示，避免誤導使用者以為對話有缺漏。
                    prependMessages(page.messages);
                }
                // 游標推進與「畫面上有沒有接到訊息」分開：這一批可能整批被隱藏規則濾光，
                // 但資料庫確實往前走了，游標要跟著走，否則按鈕按下去永遠停在原地
                state.oldestId = page.oldestId ?? state.oldestId;
                state.hasMoreOlder = page.hasMore;
            }
            setConnectionOk(true);
        } catch {
            setConnectionOk(false);
        } finally {
            state.loadingOlder = false;
            updateLoadMoreButton();
        }
    }

    async function loadNewer() {
        if (state.loadingNewer || !state.historicalView || state.noMoreNewer || state.windowNewestId == null) {
            return;
        }
        const token = state.requestToken;
        state.loadingNewer = true;
        updateLoadNewerButton();
        try {
            const page = await fetchJson(
                `api/groups/${encodeURIComponent(state.groupId)}/messages?afterId=${state.windowNewestId}`);
            if (token !== state.requestToken) {
                return;
            }
            // 游標推進與「畫面上有沒有接到訊息」分開：這一批可能整批被隱藏規則濾光，
            // 但資料庫確實往前走了，游標要跟著走（見後端的游標契約）
            const advancedTo = page.latestId ?? null;
            if (page.messages.length > 0) {
                appendMessages(page.messages, false);
            }
            if (advancedTo != null) {
                state.windowNewestId = advancedTo;
            }
            if (page.messages.length === 0 && advancedTo == null) {
                // 真的沒有更新的訊息了（不是被隱藏濾光——那種情況 latestId 會有值）。
                // lastMessageId 漂移（指向已被保留期清除的訊息）時 afterId 會永遠回 0 筆、
                // maybeExitHistoricalView 的條件永遠不成立，沒有這個 latch 的話使用者停在底部時
                // 每個捲動 tick 都會打一次空請求。
                state.noMoreNewer = true;
                state.noMoreNewerAt = state.groups.find(g => g.groupId === state.groupId)?.lastMessageId ?? null;
            }
            maybeExitHistoricalView();
            setConnectionOk(true);
        } catch {
            if (token === state.requestToken) {
                setConnectionOk(false);
            }
        } finally {
            state.loadingNewer = false;
            updateLoadNewerButton();
        }
    }

    // 判斷「是否追上最新」靠側欄資料（每 10 秒更新一次）——afterId 的回應雖然帶 latestId，
    // 但那是「這次撈到哪」，不是「全群組的最後一則是哪」，兩者在被隱藏濾光時會不同。
    // 追上之後要把即時輪詢的基準交棒給 windowNewestId，否則 pollNewer 會從舊的 newestId
    // 重新抓一次，畫面會出現重複訊息
    function maybeExitHistoricalView() {
        const group = state.groups.find(g => g.groupId === state.groupId);
        if (group == null || group.lastMessageId == null || state.windowNewestId == null) {
            return;
        }
        if (state.windowNewestId >= group.lastMessageId) {
            state.historicalView = false;
            state.newestId = state.windowNewestId;
            markGroupRead(state.groupId, state.newestId);
            updateHistoricalBanner();
            updateLoadNewerButton();
            updateFollowUi();
        }
    }

    async function pollNewer() {
        // 連線慢時輪詢可能比間隔還久，沒有這個旗標的話兩輪會讀到同一個 newestId 而把訊息插兩次
        if (!state.groupId || document.hidden || state.polling || state.loadingOlder) {
            return;
        }
        const token = state.requestToken;
        state.polling = true;
        try {
            // 歷史檢視期間不把新訊息接到視窗尾端（視窗錨定在過去某個時間點，接了會出現時間斷層）；
            // Pending 內容狀態輪詢照常，跟目前看的是不是即時畫面無關
            if (state.newestId != null && !state.historicalView) {
                const page = await fetchJson(
                    `api/groups/${encodeURIComponent(state.groupId)}/messages?afterId=${state.newestId}`);
                if (token !== state.requestToken) {
                    return;
                }
                // 這一輪可能撈到訊息但全被隱藏濾掉，游標仍要前進（理由同上）
                state.newestId = page.latestId ?? state.newestId;
                if (page.messages.length > 0) {
                    const wasFollowing = state.following;
                    appendMessages(page.messages, true);
                    // 新訊息接進目前開著的群組，同步推進已讀基準（側欄不會對正在看的群組跳未讀）
                    markGroupRead(state.groupId, state.newestId);
                    if (wasFollowing) {
                        scrollToBottom(true);
                    } else {
                        state.unreadCount += page.messages.length;
                        updateFollowUi();
                    }
                }
            }
            // 變更沒套用的這一輪還不知道哪些訊息已收回，查下載狀態會畫出紅色失敗
            if (await pollChanges(token)) {
                await pollPendingStatuses(token);
            }
            await pollPendingProfiles(token);
            setConnectionOk(true);
        } catch {
            setConnectionOk(false);
        } finally {
            state.polling = false;
        }
    }

    // 收回與編輯的輪詢。看歷史訊息時畫面上的訊息一樣可能被收回，所以不看 historicalView
    async function pollChanges(token) {
        if (state.changeCursor == null) {
            return true;
        }
        const changes = await fetchJson(
            `api/groups/${encodeURIComponent(state.groupId)}/messages/changes?since=${state.changeCursor}`);
        // 載入中的那批訊息可能是變更前讀的，還不在快取裡；這時前進游標就永遠補不到，整份留到下一輪
        if (token !== state.requestToken || state.loadingOlder || state.loadingNewer) {
            return false;
        }
        changes.removedIds.forEach(removeChangedMessage);
        changes.messages.forEach(applyChangedMessage);
        // 有變更的訊息都被清空後伺服器會回 0，比原本小也照樣採用
        state.changeCursor = changes.changeCursor;
        return true;
    }

    async function pollPendingStatuses(token) {
        if (state.pendingContentIds.size === 0) {
            return;
        }
        const pendingArray = Array.from(state.pendingContentIds);
        for (let i = 0; i < pendingArray.length; i += STATUS_POLL_BATCH_SIZE) {
            const batch = pendingArray.slice(i, i + STATUS_POLL_BATCH_SIZE);
            const ids = batch.join(',');
            const statuses = await fetchJson(`api/messages/statuses?ids=${ids}`);
            if (token !== state.requestToken) {
                return;
            }
            for (const status of statuses) {
                // Downloading 還沒到終態，繼續留在 pendingContentIds 裡讓下一輪輪詢再檢查——
                // 提早移除的話，這則訊息之後不管是變 Completed 還是 Failed 都不會再被撿回來
                // 更新畫面，會永遠卡在轉圈圈的 spinner 節點
                if (!isDownloadInProgress(status.downloadStatus)) {
                    state.pendingContentIds.delete(status.contentId);
                    updateContentNode(status);
                }
            }
        }
    }

    // 名稱／頭貼的解析輪詢總入口，掛在 3 秒的訊息輪詢尾巴上（比照 pollPendingStatuses 的做法），
    // 不另開計時器。節奏：前 PROFILE_FAST_POLL_ROUNDS 輪每次都查，之後每
    // PROFILE_SLOW_POLL_EVERY 輪查一次。沒有待解析對象時把節奏歸零，下次進新群組重新開始
    async function pollPendingProfiles(token) {
        const needsMembers = state.pendingMemberIds.size > 0;
        const needsGroup = state.chatHeaderData?.profileResolved === false
            && state.groupResolveAttempts < GROUP_RESOLVE_MAX_ATTEMPTS;

        if (!needsMembers && !needsGroup) {
            state.profilePollTick = 0;
            state.profilePollRound = 0;
            return;
        }

        state.profilePollTick++;
        if (state.profilePollRound >= PROFILE_FAST_POLL_ROUNDS
            && state.profilePollTick % PROFILE_SLOW_POLL_EVERY !== 0) {
            return;
        }
        state.profilePollRound++;

        if (needsMembers) {
            await pollPendingMembers(token);
        }
        if (needsGroup) {
            await pollGroupProfile(token);
        }
    }

    // 目前開著的群組本身的名稱／頭貼還沒定案時，查這一個群組就好，不必整份側欄重取。
    // 解析完成的那一刻順手刷新一次側欄，讓側欄那一列的名稱與頭貼同步跟上——側欄列的組裝
    // 只在 renderGroupList 一個地方，這裡不自己動 DOM，避免同一份渲染邏輯出現第二份
    async function pollGroupProfile(token) {
        if (state.groupProfilePolling) {
            return;
        }
        state.groupProfilePolling = true;
        try {
            const groupId = state.groupId;
            state.groupResolveAttempts++;
            const group = await fetchJson(`api/groups/${encodeURIComponent(groupId)}`);
            if (token !== state.requestToken || groupId !== state.groupId) {
                return;
            }
            if (hasHeaderChanged(group)) {
                updateChatHeader(group);
            } else {
                state.chatHeaderData.profileResolved = group.profileResolved;
            }
            if (group.profileResolved) {
                state.groupResolveAttempts = GROUP_RESOLVE_MAX_ATTEMPTS;
                await refreshGroupList();
            }
        } catch {
            // 靜默略過，下一輪再試；次數已經加過，不會無限重試
        } finally {
            state.groupProfilePolling = false;
        }
    }

    async function pollPendingMembers(token) {
        if (!state.groupId || document.hidden || state.memberPolling || state.pendingMemberIds.size === 0) {
            return;
        }
        state.memberPolling = true;
        try {
            const pendingArray = Array.from(state.pendingMemberIds);
            for (let i = 0; i < pendingArray.length; i += STATUS_POLL_BATCH_SIZE) {
                const batch = pendingArray.slice(i, i + STATUS_POLL_BATCH_SIZE);
                const ids = batch.map(encodeURIComponent).join(',');
                const members = await fetchJson(
                    `api/groups/${encodeURIComponent(state.groupId)}/members/resolved?ids=${ids}`);
                if (token !== state.requestToken) {
                    return;
                }
                for (const member of members) {
                    if (member.profileResolved) {
                        state.pendingMemberIds.delete(member.userId);
                        state.memberResolveAttempts.delete(member.userId);
                    } else {
                        // 有些人永遠解析不到（已退出群組、LINE 隱私設定擋住、bot 被踢出）。
                        // 沒有上限的話這些 id 會一直留在待辦裡，每 30 秒空打一次請求到使用者換群組為止
                        const attempts = (state.memberResolveAttempts.get(member.userId) ?? 0) + 1;
                        if (attempts >= MEMBER_RESOLVE_MAX_ATTEMPTS) {
                            state.pendingMemberIds.delete(member.userId);
                            state.memberResolveAttempts.delete(member.userId);
                        } else {
                            state.memberResolveAttempts.set(member.userId, attempts);
                        }
                    }
                    updateMemberNode(member);
                }
            }
        } catch {
            // 輪詢失敗靜默略過，下一輪 30 秒再試
        } finally {
            state.memberPolling = false;
        }
    }

    function updateMemberNode(member) {
        // 之後重畫列時名稱與頭貼取自快取物件，只改 DOM 會畫回解析前的舊值
        for (const message of state.messagesCache.values()) {
            if (message.userId === member.userId) {
                message.displayName = member.displayName;
                message.pictureUrl = member.pictureUrl;
                message.avatarIcon = member.avatarIcon;
            }
        }

        const selector = `[data-user-id="${CSS.escape(member.userId)}"]`;
        const nodes = els.messageList.querySelectorAll(selector);
        for (const node of nodes) {
            if (node.classList.contains('message-row')) {
                const nameEl = node.querySelector('.message-sender-name');
                if (nameEl) {
                    nameEl.textContent = member.displayName;
                }
            } else if (node.classList.contains('avatar')) {
                node.title = `${member.displayName}（${member.userId}）`;
                if (member.pictureUrl) {
                    const newAvatar = buildAvatarElement('', {
                        pictureUrl: member.pictureUrl,
                        iconKey: member.avatarIcon,
                        colorSeed: member.userId || member.displayName || '?'
                    });
                    newAvatar.dataset.userId = member.userId;
                    newAvatar.title = `${member.displayName}（${member.userId}）`;
                    const consumeAvatarClick = attachContextMenuTriggers(
                        newAvatar, (e) => showAvatarContextMenu(e, { userId: member.userId }));
                    newAvatar.addEventListener('click', (e) => {
                        if (consumeAvatarClick()) {
                            e.preventDefault();
                            e.stopPropagation();
                        }
                    });
                    node.replaceWith(newAvatar);
                }
            }
        }
    }

    // === 字體大小（存 localStorage，每台裝置各自記，不進 DB） ===

    const FONT_BASE_PX_STORAGE_KEY = 'chat-font-base-px';
    const DEFAULT_FONT_BASE_PX = 20;
    const FONT_BASE_PX_MIN = 8;
    const FONT_BASE_PX_MAX = 28;

    window.messageServiceFont = {
        FONT_BASE_PX_STORAGE_KEY,
        FONT_BASE_PX_MIN,
        FONT_BASE_PX_MAX,
        DEFAULT_FONT_BASE_PX
    };

    // 「中」檔的實際 px 大小，跟設定 modal 的「字體大小」數值輸入共用同一個 localStorage key；
    // 這裡只讀不寫——調整數值的介面在設定 modal，聊天頁的 Aa 選單維持小/中/大三檔切換。
    // 設在 document.documentElement 上（不是 #chat-app）：設定 modal 跟聊天畫面在同一個頁面，
    // 但 modal 在 DOM 裡不是 #chat-app 的子節點，掛在共同的根元素上兩邊才都吃得到
    function applyFontBasePx() {
        let saved;
        try {
            saved = parseInt(localStorage.getItem(FONT_BASE_PX_STORAGE_KEY), 10);
        } catch {
            saved = NaN;
        }
        const px = Number.isFinite(saved) && saved >= FONT_BASE_PX_MIN && saved <= FONT_BASE_PX_MAX
            ? saved
            : DEFAULT_FONT_BASE_PX;
        document.documentElement.style.setProperty('--font-base-px', `${px}px`);
    }

    // === 對話寬度（同樣存 localStorage，每台裝置各自記，不進 DB） ===

    const FULL_WIDTH_STORAGE_KEY = 'chat-full-width';

    // 未勾選時要 removeProperty 而不是設回預設值：預設寬度是由樣式表的媒體查詢決定的
    // （桌面 2/3、手機 75%），一旦在 documentElement 上留下 inline 值就會把手機版也鎖死
    function applyChatWidth() {
        let full = false;
        try {
            full = localStorage.getItem(FULL_WIDTH_STORAGE_KEY) === 'true';
        } catch {
            // localStorage 不可用就用預設寬度
        }
        if (full) {
            document.documentElement.style.setProperty('--bubble-max-width', '100%');
        } else {
            document.documentElement.style.removeProperty('--bubble-max-width');
        }
    }

    function applyFontSize(size) {
        for (const s of FONT_SIZES) {
            els.chatApp.classList.toggle(`font-size-${s}`, s === size);
        }
        for (const btn of els.fontSizeButtons) {
            btn.classList.toggle('active', btn.dataset.fontSize === size);
        }
    }

    function initFontSizeToggle() {
        applyFontBasePx();

        let saved;
        try {
            saved = localStorage.getItem(FONT_SIZE_STORAGE_KEY);
        } catch {
            saved = null;
        }
        applyFontSize(FONT_SIZES.includes(saved) ? saved : DEFAULT_FONT_SIZE);

        for (const btn of els.fontSizeButtons) {
            btn.addEventListener('click', () => {
                const size = btn.dataset.fontSize;
                applyFontSize(size);
                try {
                    localStorage.setItem(FONT_SIZE_STORAGE_KEY, size);
                } catch {
                    // localStorage 不可用（例如無痕模式）就只套用當次畫面，不用另外提示
                }
            });
        }
    }

    // === 側欄未讀數（已讀基準存 localStorage，每台裝置各自記，不進 DB） ===

    const READ_STATE_KEY = 'chat-read-state';

    function loadReadState() {
        try {
            const raw = localStorage.getItem(READ_STATE_KEY);
            const parsed = raw ? JSON.parse(raw) : null;
            // 只收「群組 → 數字」的健康條目，壞資料一律丟掉，不讓它污染後續送出的請求
            if (parsed && typeof parsed === 'object') {
                for (const [groupId, id] of Object.entries(parsed)) {
                    if (typeof id === 'number' && Number.isFinite(id)) {
                        state.readState[groupId] = id;
                    }
                }
            }
        } catch {
            // localStorage 不可用或內容毀損就當作沒有已讀紀錄，未讀數會全部從 0 起算
        }
    }

    function saveReadState() {
        try {
            localStorage.setItem(READ_STATE_KEY, JSON.stringify(state.readState));
        } catch {
            // 無痕模式等寫入失敗就只在本次工作階段記憶，不另外提示
        }
    }

    // 把某群組的已讀基準往前推進到 id（只進不退），並持久化。群組被開啟或有新訊息接進畫面時呼叫
    function markGroupRead(groupId, id) {
        if (!groupId || typeof id !== 'number' || !Number.isFinite(id)) {
            return;
        }
        if (!(state.readState[groupId] >= id)) {
            state.readState[groupId] = id;
            saveReadState();
        }
    }

    // POST /api/groups/list 帶上目前畫面上有出現群組的已讀基準。
    // state.groups 要等第一次 loadGroups 回來才有值，而 loadGroups 自己就得先呼叫這裡——這時不能過濾，
    // 否則一個基準都送不出去，而後端把「沒帶基準的群組」視為全部已讀（見 GroupsController），
    // 症狀是重新整理後整排未讀數歸零、要等下一輪輪詢才回來。readState 本身已由
    // seedReadStateForNewGroups 清成只含現存群組。
    function readRequestBody() {
        const knownGroupIds = new Set(state.groups.map(g => g.groupId));
        const read = Object.fromEntries(
            Object.entries(state.readState)
                .filter(([groupId]) => knownGroupIds.size === 0 || knownGroupIds.has(groupId))
        );
        return { read };
    }

    // 讓已讀基準跟最新的群組清單對齊：
    // 1. 第一次看到的群組（本裝置沒有任何已讀紀錄）直接以最後一則為基準視為已讀，
    //    避免初次開啟整排都跳出一大包未讀；
    // 2. 已經不存在的群組（訊息被保留期清除）把基準一併移除，
    //    請求 body 只帶目前清單中的群組，不會無限累積
    function seedReadStateForNewGroups(groups) {
        let changed = false;
        for (const group of groups) {
            if (!(group.groupId in state.readState)) {
                state.readState[group.groupId] = group.lastMessageId ?? 0;
                changed = true;
            }
        }
        const knownIds = new Set(groups.map(g => g.groupId));
        for (const groupId of Object.keys(state.readState)) {
            if (!knownIds.has(groupId)) {
                delete state.readState[groupId];
                changed = true;
            }
        }
        if (changed) {
            saveReadState();
        }
    }

    // === 側欄拖曳寬度／兩段式收合（狀態存 localStorage，每台裝置各自記，僅桌面版生效） ===

    const SIDEBAR_STATE_KEY = 'chat-sidebar-state';
    const SIDEBAR_WIDTH_KEY = 'chat-sidebar-width';
    const SIDEBAR_STATES = ['expanded', 'rail', 'hidden'];
    const SIDEBAR_MIN_WIDTH = 200;
    const SIDEBAR_MAX_WIDTH = 480;
    const SIDEBAR_DEFAULT_WIDTH = 320;
    const SIDEBAR_RAIL_WIDTH = 72;      // 與 CSS --sidebar-rail-width 對齊
    // 拖曳吸附遲滯：往內拖到 <140 吸附成窄欄，從窄欄往外拖要 >180 才切回展開，
    // 兩個門檻錯開避免在臨界點抖動
    const SIDEBAR_RAIL_SNAP_IN = 140;
    const SIDEBAR_RAIL_SNAP_OUT = 180;
    const SIDEBAR_KEYBOARD_STEP = 16;

    function clampSidebarWidth(px) {
        return Math.min(SIDEBAR_MAX_WIDTH, Math.max(SIDEBAR_MIN_WIDTH, Math.round(px)));
    }

    function setSidebarWidth(px) {
        const width = clampSidebarWidth(px);
        state.sidebarWidth = width;
        els.sidebar.style.setProperty('--sidebar-width', `${width}px`);
        els.sidebarResizer.setAttribute('aria-valuenow', String(width));
    }

    function persistSidebarWidth() {
        try {
            localStorage.setItem(SIDEBAR_WIDTH_KEY, String(state.sidebarWidth));
        } catch {
            // localStorage 不可用就只在本次工作階段記憶
        }
    }

    function applySidebarState(next) {
        state.sidebarState = next;
        els.chatApp.classList.toggle('sidebar-rail', next === 'rail');
        els.chatApp.classList.toggle('sidebar-hidden', next === 'hidden');

        const expanded = next === 'expanded';
        els.sidebarCollapseBtn.setAttribute('aria-expanded', expanded ? 'true' : 'false');
        // 收合鈕只在 expanded／rail 兩態看得到（hidden 時側欄整個消失），label 描述「按下去會怎樣」
        const label = expanded ? '收合為窄欄' : '隱藏群組列表';
        els.sidebarCollapseBtn.setAttribute('aria-label', label);
        els.sidebarCollapseBtn.title = label;

        try {
            localStorage.setItem(SIDEBAR_STATE_KEY, next);
        } catch {
            // localStorage 不可用就只在本次工作階段記憶
        }
    }

    function cycleSidebarCollapse() {
        if (state.sidebarState === 'expanded') {
            applySidebarState('rail');
        } else if (state.sidebarState === 'rail') {
            applySidebarState('hidden');
        } else {
            applySidebarState('expanded');
        }
    }

    function adjustSidebarWidthByKeyboard(delta) {
        // 鍵盤只在展開態調整寬度，不用鍵盤觸發吸附窄欄（收合走收合鈕，避免箭頭鍵誤觸）
        if (state.sidebarState !== 'expanded') {
            return;
        }
        const target = delta === -Infinity ? SIDEBAR_MIN_WIDTH
            : delta === Infinity ? SIDEBAR_MAX_WIDTH
                : state.sidebarWidth + delta;
        setSidebarWidth(target);
        persistSidebarWidth();
    }

    function initSidebarChrome() {
        els.sidebarCollapseBtn = $('sidebar-collapse-btn');
        els.sidebarExpandBtn = $('sidebar-expand-btn');
        els.sidebarResizer = $('sidebar-resizer');

        let savedWidth;
        try {
            savedWidth = parseInt(localStorage.getItem(SIDEBAR_WIDTH_KEY), 10);
        } catch {
            savedWidth = NaN;
        }
        setSidebarWidth(Number.isFinite(savedWidth) ? savedWidth : SIDEBAR_DEFAULT_WIDTH);

        let savedState;
        try {
            savedState = localStorage.getItem(SIDEBAR_STATE_KEY);
        } catch {
            savedState = null;
        }
        applySidebarState(SIDEBAR_STATES.includes(savedState) ? savedState : 'expanded');

        els.sidebarCollapseBtn.addEventListener('click', cycleSidebarCollapse);
        els.sidebarExpandBtn.addEventListener('click', () => applySidebarState('expanded'));

        let dragStartX = 0;
        let dragStartWidth = 0;

        els.sidebarResizer.addEventListener('pointerdown', (e) => {
            // 手機版沒有拖曳分隔線（單欄全螢幕），保險起見再擋一次
            if (window.matchMedia('(max-width: 768px)').matches) {
                return;
            }
            e.preventDefault();
            els.sidebarResizer.setPointerCapture(e.pointerId);
            dragStartX = e.clientX;
            dragStartWidth = state.sidebarState === 'rail' ? SIDEBAR_RAIL_WIDTH : state.sidebarWidth;
            els.chatApp.classList.add('resizing');
        });

        els.sidebarResizer.addEventListener('pointermove', (e) => {
            if (!els.sidebarResizer.hasPointerCapture(e.pointerId)) {
                return;
            }
            const width = dragStartWidth + (e.clientX - dragStartX);
            if (width < SIDEBAR_RAIL_SNAP_IN) {
                // 拖到很窄就即時預覽成窄欄
                if (state.sidebarState !== 'rail') {
                    applySidebarState('rail');
                }
            } else if (state.sidebarState === 'rail') {
                // 從窄欄往外拖，超過 SNAP_OUT 才切回展開（遲滯）
                if (width > SIDEBAR_RAIL_SNAP_OUT) {
                    applySidebarState('expanded');
                    setSidebarWidth(width);
                }
            } else {
                setSidebarWidth(width);
            }
        });

        const endDrag = (e) => {
            if (els.sidebarResizer.hasPointerCapture(e.pointerId)) {
                els.sidebarResizer.releasePointerCapture(e.pointerId);
            }
            els.chatApp.classList.remove('resizing');
            // 只有展開態才把寬度記下來；窄欄的 72px 不覆蓋記憶，回到展開時沿用上次寬度
            if (state.sidebarState === 'expanded') {
                persistSidebarWidth();
            }
        };
        els.sidebarResizer.addEventListener('pointerup', endDrag);
        els.sidebarResizer.addEventListener('pointercancel', endDrag);

        // 雙擊分隔線重設回預設寬度並展開
        els.sidebarResizer.addEventListener('dblclick', () => {
            applySidebarState('expanded');
            setSidebarWidth(SIDEBAR_DEFAULT_WIDTH);
            persistSidebarWidth();
        });

        els.sidebarResizer.addEventListener('keydown', (e) => {
            let handled = true;
            if (e.key === 'ArrowLeft') {
                adjustSidebarWidthByKeyboard(-SIDEBAR_KEYBOARD_STEP);
            } else if (e.key === 'ArrowRight') {
                adjustSidebarWidthByKeyboard(SIDEBAR_KEYBOARD_STEP);
            } else if (e.key === 'Home') {
                adjustSidebarWidthByKeyboard(-Infinity);
            } else if (e.key === 'End') {
                adjustSidebarWidthByKeyboard(Infinity);
            } else {
                handled = false;
            }
            if (handled) {
                e.preventDefault();
            }
        });
    }

    // === 初始化 ===

    async function init() {
        els.chatApp = $('chat-app');
        els.chatPanel = $('chat-panel');
        els.fullscreenGroupBar = $('fullscreen-group-bar');
        els.sidebar = $('sidebar');
        els.groupSearch = $('group-search');
        els.groupList = $('group-list');
        els.mobileBackBtn = $('mobile-back-btn');
        els.chatHeaderAvatar = $('chat-header-avatar');
        els.chatHeaderName = $('chat-header-name');
        els.chatHeaderMembers = $('chat-header-members');
        els.connectionBanner = $('connection-banner');
        els.composerStatusDot = $('composer-status-dot');
        els.composerStatusText = $('composer-status-text');
        els.loadMoreBtn = $('load-more-btn');
        els.loadNewerBtn = $('load-newer-btn');
        els.messageList = $('message-list');
        els.scrollBottomBtn = $('scroll-bottom-btn');
        els.unreadBadge = $('unread-badge');
        els.imageModal = $('image-modal');
        els.imageModalBody = $('image-modal-body');
        els.imageModalImg = $('image-modal-img');
        els.fontSizeButtons = Array.from(document.querySelectorAll('.font-size-toggle [data-font-size]'));
        els.searchToggleBtn = $('search-toggle-btn');
        els.searchPanel = $('search-panel');
        els.searchInput = $('search-input');
        els.searchCloseBtn = $('search-close-btn');
        els.searchResults = $('search-results');
        els.searchScopeButtons = Array.from(document.querySelectorAll('.search-scope-toggle [data-scope]'));
        els.historicalBanner = $('historical-banner');
        els.historicalBackBtn = $('historical-back-btn');
        els.groupDeleteModal = $('group-delete-modal');
        els.groupDeleteModalTitle = $('group-delete-modal-title');
        els.groupDeleteModalCloseBtn = $('group-delete-modal-close-btn');
        els.groupDeleteModalP1 = $('group-delete-modal-p1');
        els.groupDeleteModalP2 = $('group-delete-modal-p2');
        els.groupDeleteModalP3 = $('group-delete-modal-p3');
        els.groupDeleteCancelBtn = $('group-delete-cancel-btn');
        els.groupDeleteConfirmBtn = $('group-delete-confirm-btn');
        // 見 hideDeleteModal：淡入中被忽略的 hide() 在轉場結束後補做
        els.groupDeleteModal.addEventListener('shown.bs.modal', () => {
            if (state.pendingDeleteModalHide) {
                state.pendingDeleteModalHide = false;
                bootstrap.Modal.getInstance(els.groupDeleteModal)?.hide();
            }
        });
        els.groupDeleteModal.addEventListener('hidden.bs.modal', () => {
            state.pendingDeleteModalHide = false;
        });

        els.mergedModal = $('merged-modal');
        els.mergedModalTitle = $('merged-modal-title');
        els.mergedModalBody = $('merged-modal-body');
        els.hideUserModal = $('hide-user-confirm-modal');
        els.hideUserModalP1 = $('hide-user-confirm-p1');
        els.hideUserCancelBtn = $('hide-user-cancel-btn');
        els.hideUserConfirmBtn = $('hide-user-confirm-btn');
        els.hideUserCloseBtn = $('hide-user-confirm-close-btn');
        // 同一個「待補關」樣板：淡入中被忽略的 hide() 在轉場結束後補做
        els.hideUserModal.addEventListener('shown.bs.modal', () => {
            if (state.pendingHideUserModalHide) {
                state.pendingHideUserModalHide = false;
                bootstrap.Modal.getInstance(els.hideUserModal)?.hide();
            }
        });
        els.hideUserModal.addEventListener('hidden.bs.modal', () => {
            state.pendingHideUserModalHide = false;
        });

        initFontSizeToggle();
        applyChatWidth();
        loadReadState();
        initSidebarChrome();

        els.imageModalImg.addEventListener('click', toggleImageZoom);
        // 點空白處（不是圖片本身、也不是關閉鈕）關閉燈箱，補回全螢幕 modal 少掉的「點背景關閉」直覺
        els.imageModalBody.addEventListener('click', (e) => {
            if (e.target === els.imageModalBody) {
                bootstrap.Modal.getInstance(els.imageModal)?.hide();
            }
        });
        messageResizeObserver = new ResizeObserver(repinToBottomIfFollowing);

        els.loadMoreBtn.addEventListener('click', loadOlder);
        els.loadNewerBtn.addEventListener('click', loadNewer);
        els.groupSearch.addEventListener('input', () => renderGroupList(els.groupSearch.value));
        els.mobileBackBtn.addEventListener('click', () => els.chatApp.classList.remove('mobile-chat-open'));
        els.scrollBottomBtn.addEventListener('click', () => {
            setFollowing(true);
            scrollToBottom(true);
        });
        els.messageList.addEventListener('scroll', () => {
            const near = isNearBottom();
            if (near) {
                if (state.autoScrolling) {
                    stopAutoScroll();
                }
                if (!state.following) {
                    setFollowing(true);
                }
            } else {
                if (!state.autoScrolling) {
                    if (state.following) {
                        setFollowing(false);
                    }
                }
            }
            updateLoadMoreButton();
            if (state.historicalView && near) {
                loadNewer();
            }
        });

        els.searchToggleBtn.addEventListener('click', () => {
            if (els.searchPanel.classList.contains('d-none')) {
                openSearchPanel();
            } else {
                closeSearchPanel();
            }
        });
        els.searchCloseBtn.addEventListener('click', closeSearchPanel);
        els.searchInput.addEventListener('input', scheduleSearch);
        els.searchInput.addEventListener('keydown', (e) => {
            if (e.key === 'Escape') {
                closeSearchPanel();
                // 不讓它冒泡到全螢幕的 Esc 處理：那邊看到面板已經關掉，會接著把全螢幕也退掉，
                // 焦點在搜尋框時按一次 Esc 就跳了兩級
                e.stopPropagation();
            }
        });
        for (const btn of els.searchScopeButtons) {
            btn.addEventListener('click', () => {
                if (btn.dataset.scope === state.searchScope) {
                    return;
                }
                state.searchScope = btn.dataset.scope;
                for (const other of els.searchScopeButtons) {
                    other.classList.toggle('active', other === btn);
                }
                if (els.searchInput.value.trim()) {
                    scheduleSearch();
                }
            });
        }
        els.historicalBackBtn.addEventListener('click', () => selectGroup(state.groupId));

        attachContextMenuTriggers(els.chatPanel, (e) => showPanelContextMenu(e), isExcludedContextTarget);

        document.addEventListener('keydown', (e) => {
            if (e.key !== 'Escape' || !state.fullscreen) {
                return;
            }
            if (activeContextMenu) {
                return;
            }
            if (document.querySelector('.modal.show')) {
                return;
            }
            if (els.searchPanel && !els.searchPanel.classList.contains('d-none')) {
                closeSearchPanel();
                e.preventDefault();
                return;
            }
            e.preventDefault();
            exitFullscreen();
        });

        // 設定 modal 關掉時，如果這次開啟期間真的改了東西（名稱顯示模式、關鍵字規則等），
        // settings.js 會發這個事件——重新載入目前群組的訊息視窗＋側欄，不用使用者自己重新整理
        document.addEventListener('messageservice:settings-changed', async () => {
            await loadRules();
            applyHighlightVisualSettings();
            if (state.groupId) {
                selectGroup(state.groupId);
            }
            pollGroups();
        });

        applyHighlightVisualSettings();
        await loadRules();
        loadGroups().catch(() => setConnectionOk(false));
        setInterval(pollNewer, POLL_INTERVAL_MS);
        setInterval(pollGroups, GROUP_POLL_INTERVAL_MS);
        checkDatabaseFallback();
    }

    // SQLite 救援模式的全站警示（需求2）：救場是啟動當下決定、行程存續期間不變的狀態
    // （見 DatabaseStartupDecision），頁面載入時查一次就夠，不用輪詢。查詢失敗就安靜跳過——
    // 這只是提醒層，不該因為它把聊天頁弄壞
    async function checkDatabaseFallback() {
        try {
            const response = await fetch('api/settings/database-status');
            if (!response.ok) {
                return;
            }
            const status = await response.json();
            if (status.sqliteFallbackActive) {
                const banner = $('db-fallback-banner');
                banner.textContent =
                    `目前以 SQLite 救援模式運作——設定的 SQL Server 啟動時連線失敗` +
                    `（${status.sqliteFallbackReason || '原因不明'}），資料暫時寫入本機資料庫。` +
                    `修好 SQL Server 後重新啟動即可切回，這段期間的資料不會自動搬過去。`;
                banner.classList.remove('d-none');
            }
        } catch {
            // 提醒層失敗不影響聊天功能
        }
    }

    document.addEventListener('DOMContentLoaded', init);
})();
