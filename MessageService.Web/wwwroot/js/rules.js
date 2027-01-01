// 檢視端規則的共用邏輯：本機規則的存取、與全站規則的合併、以及命中判定。
//
// 同一份檔案要在兩個地方跑：
//   1. 瀏覽器——由 chat.js 與 settings.js 透過 window.messageServiceRules 取用；
//   2. Node——`node --test MessageService.Web.Tests/ClientScripts` 直接 require 進來測。
// 所以底下不使用任何瀏覽器專屬 API，localStorage 由呼叫端注入（Node 測試傳假的進來）。
(function (root, factory) {
    'use strict';
    const api = factory();
    if (typeof module === 'object' && module.exports) {
        module.exports = api;
    } else {
        root.messageServiceRules = api;
    }
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
    'use strict';

    // 本機規則存在瀏覽器裡，與全站規則（存資料庫）取聯集後生效。
    // 綁 origin：Core 與 Viewer 各自提供 UI 時，兩邊的本機規則不互通。
    const LOCAL_RULES_STORAGE_KEY = 'chat-local-rules';
    // 右鍵選單新增人員規則時預設存到哪裡（'global' 或 'local'）
    const RULE_DEFAULT_STORE_KEY = 'chat-rule-default-store';
    // 本機規則的結構版本。日後結構要改時靠它決定怎麼升級；讀到不認識的版本一律當成空的，
    // 寧可讓使用者重設幾條規則，也不要拿看不懂的資料去比對訊息
    const LOCAL_RULES_VERSION = 1;

    // 本機規則只支援純前端呈現的種類。隱藏類刻意排除：隱藏要能「不提示」（側欄未讀、
    // 最後訊息預覽、搜尋結果都不出現），那些全在後端算，瀏覽器裡的規則後端看不到
    const LOCAL_RULE_KINDS = ['HighlightKeyword', 'HighlightUser', 'MergeKeyword'];

    const KEYWORD_KINDS = ['HighlightKeyword', 'MergeKeyword', 'HideKeyword'];
    const USER_KINDS = ['HighlightUser', 'HideUser'];

    function isKeywordKind(kind) {
        return KEYWORD_KINDS.includes(kind);
    }

    function isUserKind(kind) {
        return USER_KINDS.includes(kind);
    }

    function canStoreLocally(kind) {
        return LOCAL_RULE_KINDS.includes(kind);
    }

    /// 讀取本機規則。任何異常（沒有 localStorage、JSON 壞掉、版本不認識、結構不對）
    /// 一律回空陣列並在 onError 回報——規則讀不出來不該讓整個聊天頁掛掉。
    function loadLocalRules(storage, onError) {
        let raw;
        try {
            raw = storage.getItem(LOCAL_RULES_STORAGE_KEY);
        } catch (err) {
            onError?.('讀取本機規則失敗', err);
            return [];
        }

        if (!raw) {
            return [];
        }

        let parsed;
        try {
            parsed = JSON.parse(raw);
        } catch (err) {
            onError?.('本機規則格式損壞，已忽略', err);
            return [];
        }

        if (!parsed || parsed.version !== LOCAL_RULES_VERSION || !Array.isArray(parsed.rules)) {
            onError?.('本機規則格式不符，已忽略', null);
            return [];
        }

        // 逐條檢查：壞掉的單筆略過就好，不要因為一條壞的把整批丟掉
        return parsed.rules.filter(isValidLocalRule).map(normalizeLocalRule);
    }

    function isValidLocalRule(rule) {
        if (!rule || typeof rule.localId !== 'string' || !canStoreLocally(rule.kind)) {
            return false;
        }
        if (isKeywordKind(rule.kind)) {
            return typeof rule.keyword === 'string' && rule.keyword.trim().length > 0;
        }
        return typeof rule.userId === 'string' && rule.userId.trim().length > 0;
    }

    function normalizeLocalRule(rule) {
        const applyToAllGroups = rule.applyToAllGroups !== false;
        return {
            localId: rule.localId,
            kind: rule.kind,
            keyword: isKeywordKind(rule.kind) ? rule.keyword.trim() : null,
            userId: isUserKind(rule.kind) ? rule.userId.trim() : null,
            applyToAllGroups,
            groupIds: applyToAllGroups || !Array.isArray(rule.groupIds) ? [] : rule.groupIds.slice(),
            source: 'local'
        };
    }

    /// 寫回本機規則。寫入失敗（隱私模式、配額滿）要讓呼叫端知道，不能靜默吞掉——
    /// 使用者以為存好了、下次打開卻不見，比當場報錯更糟
    function saveLocalRules(storage, rules, onError) {
        try {
            storage.setItem(LOCAL_RULES_STORAGE_KEY, JSON.stringify({
                version: LOCAL_RULES_VERSION,
                rules
            }));
            return true;
        } catch (err) {
            onError?.('本機規則儲存失敗', err);
            return false;
        }
    }

    function createLocalId() {
        // crypto.randomUUID 在舊瀏覽器與部分非安全來源不存在，退回時間戳加亂數即可——
        // 這個 id 只在本機用來識別自己的規則，不需要全域唯一
        if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
            return crypto.randomUUID();
        }
        return `local-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;
    }

    function addLocalRule(storage, rule, onError) {
        const rules = loadLocalRules(storage, onError);
        const created = normalizeLocalRule({ ...rule, localId: createLocalId() });
        rules.push(created);
        return saveLocalRules(storage, rules, onError) ? created : null;
    }

    function removeLocalRule(storage, localId, onError) {
        const rules = loadLocalRules(storage, onError);
        const remaining = rules.filter(r => r.localId !== localId);
        if (remaining.length === rules.length) {
            return false;
        }
        return saveLocalRules(storage, remaining, onError);
    }

    function loadDefaultStore(storage) {
        try {
            return storage.getItem(RULE_DEFAULT_STORE_KEY) === 'local' ? 'local' : 'global';
        } catch {
            return 'global';
        }
    }

    function saveDefaultStore(storage, value) {
        try {
            storage.setItem(RULE_DEFAULT_STORE_KEY, value === 'local' ? 'local' : 'global');
            return true;
        } catch {
            return false;
        }
    }

    /// 全站規則（來自 API）與本機規則的聯集。兩邊各自標上 source，設定頁要靠它顯示來源、
    /// 也要靠它決定刪除時該打 API 還是改 localStorage
    function mergeRules(globalRules, localRules) {
        const normalizedGlobal = (Array.isArray(globalRules) ? globalRules : []).map(r => ({
            id: r.id,
            kind: r.kind,
            keyword: r.keyword ?? null,
            userId: r.userId ?? null,
            applyToAllGroups: r.applyToAllGroups !== false,
            groupIds: Array.isArray(r.groupIds) ? r.groupIds.slice() : [],
            displayName: r.displayName ?? null,
            groupName: r.groupName ?? null,
            source: 'global'
        }));
        return normalizedGlobal.concat(Array.isArray(localRules) ? localRules : []);
    }

    function matchesScope(rule, groupId) {
        if (rule.applyToAllGroups) {
            return true;
        }
        return !!groupId && Array.isArray(rule.groupIds) && rule.groupIds.includes(groupId);
    }

    /// 取得訊息命中的關鍵字（指定種類），依長度由長到短排序。
    /// 排序是給呼叫端標記文字用的：短關鍵字先切下去會把長關鍵字切斷
    /// （同時有「緊急」與「緊急狀況」時，只該標出「緊急狀況」）
    function matchedKeywords(rules, kind, message, groupId) {
        if (!message || typeof message.text !== 'string' || message.text.length === 0) {
            return [];
        }
        const textLower = message.text.toLowerCase();
        const matched = new Set();
        for (const rule of rules) {
            if (rule.kind !== kind || !rule.keyword) {
                continue;
            }
            if (matchesScope(rule, groupId) && textLower.includes(rule.keyword.toLowerCase())) {
                matched.add(rule.keyword);
            }
        }
        return Array.from(matched).sort((a, b) => b.length - a.length);
    }

    function matchesUserKind(rules, kind, message, groupId) {
        if (!message || !message.userId) {
            return false;
        }
        for (const rule of rules) {
            if (rule.kind === kind && rule.userId === message.userId && matchesScope(rule, groupId)) {
                return true;
            }
        }
        return false;
    }

    /// 這則訊息要不要高亮：關鍵字或人員任一命中即可
    function isHighlighted(rules, message, groupId) {
        return matchedKeywords(rules, 'HighlightKeyword', message, groupId).length > 0
            || matchesUserKind(rules, 'HighlightUser', message, groupId);
    }

    // === 訊息合併 ===
    //
    // 「連續命中同一個合併關鍵字」的訊息收合成一列。什麼算「連續」：畫面順序上相鄰、
    // 同一天、都是文字訊息、而且命中的是**同一個**關鍵字。中間插進任何不符合的訊息就中斷，
    // 下一則再命中時重新累計。
    //
    // 這裡只算「要產生哪些列」，不碰 DOM——同一份邏輯要能在 Node 測試裡跑。

    /// 一則訊息命中的合併關鍵字（沒有則為 null）。命中多個時取最長的那個：
    /// 同時有「+1」與「+10」規則時，「OO+10」應該歸在「+10」這一組，不是「+1」
    function mergeKeywordOf(rules, message, groupId) {
        if (!message || message.messageType !== 'text') {
            return null;
        }
        const matched = matchedKeywords(rules, 'MergeKeyword', message, groupId);
        return matched.length > 0 ? matched[0] : null;
    }

    /// 把一批訊息算成一串操作。每個操作是下列之一：
    ///   { type: 'separator', message }        插一條日期分隔線
    ///   { type: 'message', message, showAvatarAndName }  一般訊息列
    ///   { type: 'group', keyword, dateKey, messages }    合併列（至少兩則）
    ///
    /// tail 是「接續點的狀態」，讓呼叫端能跨批次接續（輪詢一則一則進來也要能併進上一列）：
    ///   { dateKey, senderId, mergeKeyword, groupMessages }
    /// 回傳 { operations, tail }。
    function planMessageRows(rules, messages, groupId, tail) {
        const operations = [];
        let dateKey = tail?.dateKey ?? null;
        let senderId = tail?.senderId ?? null;
        let mergeKeyword = tail?.mergeKeyword ?? null;
        let groupMessages = tail?.groupMessages ? tail.groupMessages.slice() : [];

        // 把累積中的那一組結算掉：滿兩則才成為合併列，只有一則就退回普通訊息列
        function flush() {
            if (groupMessages.length === 0) {
                return;
            }
            if (groupMessages.length === 1) {
                operations.push({ type: 'message', message: groupMessages[0], showAvatarAndName: true });
            } else {
                operations.push({
                    type: 'group',
                    keyword: mergeKeyword,
                    dateKey,
                    messages: groupMessages.slice()
                });
            }
            groupMessages = [];
            mergeKeyword = null;
            // 合併列之後發言者連續性歸零：下一則一般訊息要重新長出頭貼與名稱
            senderId = null;
        }

        for (const message of messages) {
            const key = dateKeyOf(message);
            if (key !== dateKey) {
                flush();
                operations.push({ type: 'separator', message });
                dateKey = key;
                senderId = null;
            }

            const keyword = mergeKeywordOf(rules, message, groupId);

            if (keyword !== null && keyword === mergeKeyword) {
                // 同一組繼續累積
                groupMessages.push(message);
                continue;
            }

            // 命中別的關鍵字、或這則不命中：先把上一組結算掉
            flush();

            if (keyword !== null) {
                mergeKeyword = keyword;
                groupMessages = [message];
                continue;
            }

            const showAvatarAndName = message.userId !== senderId;
            senderId = message.userId;
            operations.push({ type: 'message', message, showAvatarAndName });
        }

        // 尾端那一組先不結算：下一批可能還會接上去。呼叫端要顯示時自己看 tail
        return {
            operations,
            tail: { dateKey, senderId, mergeKeyword, groupMessages: groupMessages.slice() }
        };
    }

    /// 把 tail 裡還沒結算的那一組收掉，得到最後的操作（呼叫端在這一批渲染完後呼叫）
    function flushTail(tail) {
        if (!tail || tail.groupMessages.length === 0) {
            return { operations: [], tail: { ...tail, mergeKeyword: null, groupMessages: [] } };
        }
        if (tail.groupMessages.length === 1) {
            return {
                operations: [{ type: 'message', message: tail.groupMessages[0], showAvatarAndName: true }],
                tail: { dateKey: tail.dateKey, senderId: tail.groupMessages[0].userId, mergeKeyword: null, groupMessages: [] }
            };
        }
        return {
            operations: [{
                type: 'group',
                keyword: tail.mergeKeyword,
                dateKey: tail.dateKey,
                messages: tail.groupMessages.slice()
            }],
            tail: { dateKey: tail.dateKey, senderId: null, mergeKeyword: null, groupMessages: [] }
        };
    }

    function dateKeyOf(message) {
        // 與 chat.js 的 dateKey 同一套：以本地時區的年月日為準
        const d = new Date(message.eventTimestamp);
        return `${d.getFullYear()}-${d.getMonth() + 1}-${d.getDate()}`;
    }

    // === 收回與編輯 ===

    /// 訊息後面要加的狀態文字。已收回時不再標示編輯，沒有狀態回 null
    function messageStatusLabel(message) {
        if (message?.isUnsent) {
            return '(已刪除)';
        }
        return message?.isEdited ? '(已編輯)' : null;
    }

    // 與後端 MessagePreviewFormatter 的類型標籤一致，同一則訊息在側欄與訊息區才會是同一個稱呼
    const MEDIA_LABELS = {
        sticker: '[貼圖]',
        image: '[圖片]',
        video: '[影片]',
        audio: '[語音訊息]',
        file: '[檔案]'
    };

    /// 媒體在下載完成前就被收回時顯示的占位文字：內容拿不到了，不該轉圈或顯示失敗
    function unsentMediaPlaceholder(message) {
        if (!message?.isUnsent || message.messageType === 'text'
            || message.content?.downloadStatus === 'Completed') {
            return null;
        }
        return MEDIA_LABELS[message.messageType] ?? '[訊息]';
    }

    function mergedUnsentLabel(messages) {
        const count = messages.filter(m => m.isUnsent).length;
        return count > 0 ? `（${count} 則已刪除）` : null;
    }

    /// 從接續狀態拿掉一則訊息，回傳新的 tail。senderId 一律歸零：
    /// 不歸零的話同一人的下一則不會長出頭貼與名稱，會被看成是別人說的
    function removeFromTail(tail, messageId) {
        if (!tail) {
            return null;
        }
        const groupMessages = tail.groupMessages.filter(m => m.id !== messageId);
        return {
            dateKey: tail.dateKey,
            senderId: null,
            mergeKeyword: groupMessages.length > 0 ? tail.mergeKeyword : null,
            groupMessages
        };
    }

    return {
        LOCAL_RULES_STORAGE_KEY,
        RULE_DEFAULT_STORE_KEY,
        LOCAL_RULES_VERSION,
        LOCAL_RULE_KINDS,
        KEYWORD_KINDS,
        USER_KINDS,
        isKeywordKind,
        isUserKind,
        canStoreLocally,
        loadLocalRules,
        saveLocalRules,
        addLocalRule,
        removeLocalRule,
        loadDefaultStore,
        saveDefaultStore,
        mergeRules,
        matchesScope,
        matchedKeywords,
        matchesUserKind,
        isHighlighted,
        mergeKeywordOf,
        planMessageRows,
        flushTail,
        dateKeyOf,
        messageStatusLabel,
        unsentMediaPlaceholder,
        mergedUnsentLabel,
        removeFromTail
    };
});
