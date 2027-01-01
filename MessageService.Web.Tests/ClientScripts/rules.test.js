// 前端規則模組的測試。執行方式（不需要 npm install，Node 內建測試執行器）：
//   node --test MessageService.Web.Tests/ClientScripts
const test = require('node:test');
const assert = require('node:assert');
const path = require('node:path');

const rules = require(path.join(__dirname, '../../MessageService.Web/wwwroot/js/rules.js'));

/// 假的 localStorage：可以指定「讀取時丟例外」或「寫入時丟例外」，
/// 用來驗隱私模式與配額滿的情況
function createStorage(initial = {}, options = {}) {
    const data = { ...initial };
    return {
        data,
        getItem(key) {
            if (options.throwOnRead) {
                throw new Error('read blocked');
            }
            return Object.prototype.hasOwnProperty.call(data, key) ? data[key] : null;
        },
        setItem(key, value) {
            if (options.throwOnWrite) {
                throw new Error('quota exceeded');
            }
            data[key] = value;
        }
    };
}

function storedRules(storage) {
    return JSON.parse(storage.data[rules.LOCAL_RULES_STORAGE_KEY]).rules;
}

test('新增的本機規則讀得回來，欄位正規化正確', () => {
    const storage = createStorage();
    const created = rules.addLocalRule(storage, {
        kind: 'HighlightKeyword',
        keyword: '  緊急  ',
        applyToAllGroups: true
    });

    assert.ok(created.localId);
    assert.strictEqual(created.keyword, '緊急', '前後空白要去掉');
    assert.strictEqual(created.userId, null, '關鍵字類的 userId 應為 null');
    assert.strictEqual(created.source, 'local');

    const loaded = rules.loadLocalRules(storage);
    assert.strictEqual(loaded.length, 1);
    assert.strictEqual(loaded[0].keyword, '緊急');
});

test('JSON 損壞時回空陣列並回報，不丟例外', () => {
    const storage = createStorage({ [rules.LOCAL_RULES_STORAGE_KEY]: '{壞掉的 JSON' });
    const errors = [];
    const loaded = rules.loadLocalRules(storage, (msg) => errors.push(msg));

    assert.deepStrictEqual(loaded, []);
    assert.strictEqual(errors.length, 1, '要回報一次錯誤讓呼叫端能提示使用者');
});

test('版本不認識時整批忽略', () => {
    const storage = createStorage({
        [rules.LOCAL_RULES_STORAGE_KEY]: JSON.stringify({
            version: 999,
            rules: [{ localId: 'a', kind: 'HighlightKeyword', keyword: '舊格式' }]
        })
    });
    const errors = [];
    assert.deepStrictEqual(rules.loadLocalRules(storage, (m) => errors.push(m)), []);
    assert.strictEqual(errors.length, 1);
});

test('單筆壞掉只略過那一筆，其餘照常載入', () => {
    const storage = createStorage({
        [rules.LOCAL_RULES_STORAGE_KEY]: JSON.stringify({
            version: rules.LOCAL_RULES_VERSION,
            rules: [
                { localId: 'a', kind: 'HighlightKeyword', keyword: '好的' },
                { localId: 'b', kind: 'HighlightKeyword', keyword: '   ' },
                { localId: 'c', kind: 'HideKeyword', keyword: '不該存在本機' },
                { localId: 'd', kind: 'HighlightUser', userId: 'U1' }
            ]
        })
    });

    const loaded = rules.loadLocalRules(storage);
    assert.deepStrictEqual(loaded.map(r => r.localId), ['a', 'd'],
        '空白關鍵字與隱藏類（本機不支援）都要被濾掉');
});

test('讀取丟例外時回空陣列並回報', () => {
    const storage = createStorage({}, { throwOnRead: true });
    const errors = [];
    assert.deepStrictEqual(rules.loadLocalRules(storage, (m) => errors.push(m)), []);
    assert.strictEqual(errors.length, 1);
});

test('寫入丟例外時回報失敗，不假裝成功', () => {
    const storage = createStorage({}, { throwOnWrite: true });
    const errors = [];
    const created = rules.addLocalRule(storage, { kind: 'MergeKeyword', keyword: '+1' }, (m) => errors.push(m));

    assert.strictEqual(created, null, '存不進去就不能回傳看起來成功的物件');
    assert.strictEqual(errors.length, 1);
});

test('刪除本機規則', () => {
    const storage = createStorage();
    const a = rules.addLocalRule(storage, { kind: 'MergeKeyword', keyword: '+1' });
    rules.addLocalRule(storage, { kind: 'MergeKeyword', keyword: '收到' });

    assert.strictEqual(rules.removeLocalRule(storage, a.localId), true);
    assert.deepStrictEqual(storedRules(storage).map(r => r.keyword), ['收到']);
    assert.strictEqual(rules.removeLocalRule(storage, '不存在的 id'), false);
});

test('隱藏類不可存本機', () => {
    assert.strictEqual(rules.canStoreLocally('HighlightKeyword'), true);
    assert.strictEqual(rules.canStoreLocally('MergeKeyword'), true);
    assert.strictEqual(rules.canStoreLocally('HighlightUser'), true);
    assert.strictEqual(rules.canStoreLocally('HideKeyword'), false,
        '隱藏要能「不提示」，那是後端算的，本機規則後端看不到');
    assert.strictEqual(rules.canStoreLocally('HideUser'), false);
});

test('全站與本機規則取聯集，各自帶 source', () => {
    const merged = rules.mergeRules(
        [{ id: 1, kind: 'HighlightKeyword', keyword: '全站', applyToAllGroups: true, groupIds: [] }],
        [{ localId: 'x', kind: 'HighlightKeyword', keyword: '本機', applyToAllGroups: true, groupIds: [], source: 'local' }]
    );

    assert.strictEqual(merged.length, 2);
    assert.strictEqual(merged[0].source, 'global');
    assert.strictEqual(merged[1].source, 'local');
});

test('關鍵字命中：不分大小寫、長的排前面', () => {
    const set = rules.mergeRules([
        { id: 1, kind: 'HighlightKeyword', keyword: '緊急', applyToAllGroups: true, groupIds: [] },
        { id: 2, kind: 'HighlightKeyword', keyword: '緊急狀況', applyToAllGroups: true, groupIds: [] },
        { id: 3, kind: 'HighlightKeyword', keyword: 'URGENT', applyToAllGroups: true, groupIds: [] }
    ], []);

    const matched = rules.matchedKeywords(set, 'HighlightKeyword', { text: '這是緊急狀況 urgent' }, 'G1');
    // 排序依「字元數」不是視覺寬度：URGENT 是 6 個字元，比 4 個字元的「緊急狀況」長。
    // 標記文字時是按字元位置切的，所以字元數才是正確的依據
    assert.deepStrictEqual(matched, ['URGENT', '緊急狀況', '緊急'],
        '長度由長到短，短的先切會把長的切斷');
});

test('關鍵字命中只看指定種類', () => {
    const set = rules.mergeRules([
        { id: 1, kind: 'MergeKeyword', keyword: '+1', applyToAllGroups: true, groupIds: [] }
    ], []);

    assert.deepStrictEqual(rules.matchedKeywords(set, 'HighlightKeyword', { text: 'OO+1' }, 'G1'), []);
    assert.deepStrictEqual(rules.matchedKeywords(set, 'MergeKeyword', { text: 'OO+1' }, 'G1'), ['+1']);
});

test('範圍：指定群組的規則只在該群組生效', () => {
    const set = rules.mergeRules([
        { id: 1, kind: 'HighlightKeyword', keyword: '限定', applyToAllGroups: false, groupIds: ['G1'] }
    ], []);

    assert.deepStrictEqual(rules.matchedKeywords(set, 'HighlightKeyword', { text: '限定' }, 'G1'), ['限定']);
    assert.deepStrictEqual(rules.matchedKeywords(set, 'HighlightKeyword', { text: '限定' }, 'G2'), []);
    assert.deepStrictEqual(rules.matchedKeywords(set, 'HighlightKeyword', { text: '限定' }, null), [],
        '沒有目前群組時，指定群組的規則不該命中');
});

test('人員規則：全部群組與單一群組', () => {
    const set = rules.mergeRules([
        { id: 1, kind: 'HighlightUser', userId: 'U1', applyToAllGroups: true, groupIds: [] },
        { id: 2, kind: 'HighlightUser', userId: 'U2', applyToAllGroups: false, groupIds: ['G1'] }
    ], []);

    assert.strictEqual(rules.matchesUserKind(set, 'HighlightUser', { userId: 'U1' }, 'G9'), true);
    assert.strictEqual(rules.matchesUserKind(set, 'HighlightUser', { userId: 'U2' }, 'G1'), true);
    assert.strictEqual(rules.matchesUserKind(set, 'HighlightUser', { userId: 'U2' }, 'G2'), false);
    assert.strictEqual(rules.matchesUserKind(set, 'HighlightUser', { userId: null }, 'G1'), false);
});

test('高亮判定：關鍵字或人員任一命中，本機規則同樣生效', () => {
    const set = rules.mergeRules(
        [{ id: 1, kind: 'HighlightKeyword', keyword: '全站字', applyToAllGroups: true, groupIds: [] }],
        [{ localId: 'x', kind: 'HighlightUser', userId: 'U1', applyToAllGroups: true, groupIds: [], source: 'local' }]
    );

    assert.strictEqual(rules.isHighlighted(set, { text: '有全站字', userId: 'U9' }, 'G1'), true);
    assert.strictEqual(rules.isHighlighted(set, { text: '沒命中', userId: 'U1' }, 'G1'), true, '本機人員規則要生效');
    assert.strictEqual(rules.isHighlighted(set, { text: '沒命中', userId: 'U9' }, 'G1'), false);
});

test('右鍵新增的預設儲存位置', () => {
    const storage = createStorage();
    assert.strictEqual(rules.loadDefaultStore(storage), 'global', '預設存全站');

    rules.saveDefaultStore(storage, 'local');
    assert.strictEqual(rules.loadDefaultStore(storage), 'local');

    rules.saveDefaultStore(storage, '亂填');
    assert.strictEqual(rules.loadDefaultStore(storage), 'global', '不認識的值回退成全站');
});

// === 訊息合併 ===

function msg(id, text, userId = 'U1', day = 1, type = 'text') {
    return {
        id,
        text,
        userId,
        messageType: type,
        eventTimestamp: new Date(2026, 0, day, 10, 0, 0).toISOString()
    };
}

const mergeRuleSet = rules.mergeRules([
    { id: 1, kind: 'MergeKeyword', keyword: '+1', applyToAllGroups: true, groupIds: [] }
], []);

function plan(messages, ruleSet = mergeRuleSet) {
    const first = rules.planMessageRows(ruleSet, messages, 'G1', null);
    const last = rules.flushTail(first.tail);
    return first.operations.concat(last.operations);
}

test('合併：連續三則命中收成一列', () => {
    const ops = plan([msg(1, 'AA+1'), msg(2, 'BB+1'), msg(3, 'CC+1')]);
    const groups = ops.filter(o => o.type === 'group');
    assert.strictEqual(groups.length, 1);
    assert.strictEqual(groups[0].keyword, '+1');
    assert.deepStrictEqual(groups[0].messages.map(m => m.id), [1, 2, 3]);
});

test('合併：只有一則不收合，維持普通訊息列', () => {
    const ops = plan([msg(1, 'AA+1')]);
    assert.strictEqual(ops.filter(o => o.type === 'group').length, 0);
    assert.strictEqual(ops.filter(o => o.type === 'message').length, 1);
});

test('合併：被不命中的訊息中斷後重新累計', () => {
    const ops = plan([
        msg(1, 'AA+1'), msg(2, 'BB+1'),
        msg(3, '插話'),
        msg(4, 'CC+1'), msg(5, 'DD+1')
    ]);
    const groups = ops.filter(o => o.type === 'group');
    assert.strictEqual(groups.length, 2, '中斷後要重新累計成第二組');
    assert.deepStrictEqual(groups[0].messages.map(m => m.id), [1, 2]);
    assert.deepStrictEqual(groups[1].messages.map(m => m.id), [4, 5]);
});

test('合併：跨日中斷', () => {
    const ops = plan([
        msg(1, 'AA+1', 'U1', 1), msg(2, 'BB+1', 'U1', 1),
        msg(3, 'CC+1', 'U1', 2), msg(4, 'DD+1', 'U1', 2)
    ]);
    const groups = ops.filter(o => o.type === 'group');
    assert.strictEqual(groups.length, 2, '不同日期不能併成一列');
    assert.strictEqual(ops.filter(o => o.type === 'separator').length, 2);
});

test('合併：不同關鍵字各自成列', () => {
    const twoKeywords = rules.mergeRules([
        { id: 1, kind: 'MergeKeyword', keyword: '+1', applyToAllGroups: true, groupIds: [] },
        { id: 2, kind: 'MergeKeyword', keyword: '收到', applyToAllGroups: true, groupIds: [] }
    ], []);
    const ops = plan([
        msg(1, 'AA+1'), msg(2, 'BB+1'),
        msg(3, '收到'), msg(4, '我也收到')
    ], twoKeywords);
    const groups = ops.filter(o => o.type === 'group');
    assert.strictEqual(groups.length, 2);
    assert.strictEqual(groups[0].keyword, '+1');
    assert.strictEqual(groups[1].keyword, '收到');
});

test('合併：命中多個關鍵字時取最長的那個', () => {
    const overlapping = rules.mergeRules([
        { id: 1, kind: 'MergeKeyword', keyword: '+1', applyToAllGroups: true, groupIds: [] },
        { id: 2, kind: 'MergeKeyword', keyword: '+10', applyToAllGroups: true, groupIds: [] }
    ], []);
    // 「+10」同時含有「+1」，應歸在「+10」這一組
    const ops = plan([msg(1, 'AA+10'), msg(2, 'BB+10')], overlapping);
    const group = ops.find(o => o.type === 'group');
    assert.strictEqual(group.keyword, '+10');
});

test('合併：非文字訊息不參與（貼圖不會被併進去）', () => {
    const ops = plan([
        msg(1, 'AA+1'), msg(2, 'BB+1'),
        msg(3, null, 'U1', 1, 'sticker'),
        msg(4, 'CC+1'), msg(5, 'DD+1')
    ]);
    const groups = ops.filter(o => o.type === 'group');
    assert.strictEqual(groups.length, 2, '貼圖要中斷合併');
});

test('合併：輪詢逐則接進來能累加到同一列', () => {
    // 第一批兩則
    let step = rules.planMessageRows(mergeRuleSet, [msg(1, 'AA+1'), msg(2, 'BB+1')], 'G1', null);
    assert.strictEqual(step.operations.filter(o => o.type === 'group').length, 0,
        '尾端那組先不結算，下一批可能還會接上去');
    assert.strictEqual(step.tail.groupMessages.length, 2);

    // 第二批再一則，應該累加到同一組
    step = rules.planMessageRows(mergeRuleSet, [msg(3, 'CC+1')], 'G1', step.tail);
    assert.strictEqual(step.tail.groupMessages.length, 3);

    const final = rules.flushTail(step.tail);
    const group = final.operations.find(o => o.type === 'group');
    assert.deepStrictEqual(group.messages.map(m => m.id), [1, 2, 3]);
});

test('合併：跨批次被中斷時前一組會結算', () => {
    let step = rules.planMessageRows(mergeRuleSet, [msg(1, 'AA+1'), msg(2, 'BB+1')], 'G1', null);
    step = rules.planMessageRows(mergeRuleSet, [msg(3, '插話')], 'G1', step.tail);
    const groups = step.operations.filter(o => o.type === 'group');
    assert.strictEqual(groups.length, 1, '被中斷時上一組要在這一批結算掉');
    assert.deepStrictEqual(groups[0].messages.map(m => m.id), [1, 2]);
});

test('合併：範圍不符的規則不生效', () => {
    const scoped = rules.mergeRules([
        { id: 1, kind: 'MergeKeyword', keyword: '+1', applyToAllGroups: false, groupIds: ['G9'] }
    ], []);
    const first = rules.planMessageRows(scoped, [msg(1, 'AA+1'), msg(2, 'BB+1')], 'G1', null);
    const ops = first.operations.concat(rules.flushTail(first.tail).operations);
    assert.strictEqual(ops.filter(o => o.type === 'group').length, 0);
});

test('合併：合併列之後的一般訊息重新長出頭貼', () => {
    const ops = plan([msg(1, 'AA+1', 'U1'), msg(2, 'BB+1', 'U1'), msg(3, '之後', 'U1')]);
    const after = ops.filter(o => o.type === 'message').at(-1);
    assert.strictEqual(after.showAvatarAndName, true,
        '合併列打斷了連續性，同一個人的下一則也要重新顯示頭貼與名稱');
});

test('合併：單則命中後被中斷，退回普通訊息列（不是只有一則的合併列）', () => {
    // 這條走的是「中途結算」那條路徑，跟上面「只有一則」那條走的尾端結算不同分支
    const ops = plan([msg(1, 'AA+1'), msg(2, '插話'), msg(3, 'BB+1'), msg(4, 'CC+1')]);
    const groups = ops.filter(o => o.type === 'group');
    assert.strictEqual(groups.length, 1, '前面那則單獨命中的不該變成合併列');
    assert.deepStrictEqual(groups[0].messages.map(m => m.id), [3, 4]);
    assert.strictEqual(ops.filter(o => o.type === 'message').length, 2, '第 1 則與第 2 則都是普通列');
});

// === 收回與編輯 ===

test('狀態文字：收回與編輯各有標示，兩者都有只顯示已刪除', () => {
    assert.strictEqual(rules.messageStatusLabel({ isUnsent: true, isEdited: false }), '(已刪除)');
    assert.strictEqual(rules.messageStatusLabel({ isUnsent: false, isEdited: true }), '(已編輯)');
    assert.strictEqual(rules.messageStatusLabel({ isUnsent: true, isEdited: true }), '(已刪除)');
});

test('狀態文字：沒有收回也沒有編輯回 null', () => {
    assert.strictEqual(rules.messageStatusLabel({ isUnsent: false, isEdited: false }), null);
});

test('占位文字：下載完成前就收回的媒體依類型顯示', () => {
    const unsent = (messageType, downloadStatus) => rules.unsentMediaPlaceholder({
        messageType,
        isUnsent: true,
        content: downloadStatus ? { downloadStatus } : null
    });
    assert.strictEqual(unsent('image', 'Pending'), '[圖片]');
    assert.strictEqual(unsent('video', 'Downloading'), '[影片]');
    assert.strictEqual(unsent('audio', 'Failed'), '[語音訊息]');
    assert.strictEqual(unsent('file', null), '[檔案]');
    assert.strictEqual(unsent('sticker', null), '[貼圖]');
    assert.strictEqual(unsent('location', null), '[訊息]');
});

test('占位文字：沒收回、文字訊息、已下載完成都不用占位', () => {
    const pending = { downloadStatus: 'Pending' };
    assert.strictEqual(rules.unsentMediaPlaceholder(
        { messageType: 'image', isUnsent: false, content: pending }), null);
    assert.strictEqual(rules.unsentMediaPlaceholder({ messageType: 'text', isUnsent: true }), null);
    assert.strictEqual(rules.unsentMediaPlaceholder(
        { messageType: 'image', isUnsent: true, content: { downloadStatus: 'Completed' } }), null);
});

test('合併列標記：計算已收回的則數', () => {
    assert.strictEqual(rules.mergedUnsentLabel(
        [{ isUnsent: true }, { isUnsent: false }, { isUnsent: true }]), '（2 則已刪除）');
});

test('合併列標記：沒有收回回 null', () => {
    assert.strictEqual(rules.mergedUnsentLabel([{ isUnsent: false }, { isUnsent: false }]), null);
});

test('尾端移除：拿掉指定訊息、senderId 歸零，原物件不變', () => {
    const tail = { dateKey: 'd', senderId: 'U1', mergeKeyword: '+1', groupMessages: [{ id: 1 }, { id: 2 }] };
    const next = rules.removeFromTail(tail, 1);
    assert.deepStrictEqual(next, { dateKey: 'd', senderId: null, mergeKeyword: '+1', groupMessages: [{ id: 2 }] });
    assert.strictEqual(tail.senderId, 'U1');
    assert.strictEqual(tail.groupMessages.length, 2);
});

test('尾端移除：清空後合併關鍵字歸零，下一則不會接回被移除的訊息', () => {
    const first = rules.planMessageRows(mergeRuleSet, [msg(1, '前一則', 'U1'), msg(2, 'AA+1', 'U1')], 'G1', null);
    const tail = rules.removeFromTail(first.tail, 2);
    assert.strictEqual(tail.mergeKeyword, null);
    assert.deepStrictEqual(rules.flushTail(tail).operations, []);

    const next = rules.planMessageRows(mergeRuleSet, [msg(3, '下一則', 'U1')], 'G1', tail);
    assert.deepStrictEqual(next.operations.map(o => o.message.id), [3]);
    assert.strictEqual(next.operations[0].showAvatarAndName, true);
});

test('尾端移除：沒有接續狀態回 null', () => {
    assert.strictEqual(rules.removeFromTail(null, 1), null);
});
