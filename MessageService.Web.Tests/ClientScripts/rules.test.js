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
