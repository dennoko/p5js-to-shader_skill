# 04. フラグメントシェーダー実装の工夫と落とし穴

---

## 1. 処理順序（この順番に意味がある）

```hlsl
float4 frag(v2f i) : SV_Target
{
    // 1. UV → 描画エリアのローカル座標
    float2 st = (i.uv - _AreaOffset.xy) / _AreaScale.xy;
    if (_FlipY > 0.5) st.y = 1.0 - st.y;
    float2 p = _Region.xy + st * _Region.zw;

    // 2. ★ 微分は分岐の前に取る（RULE-3）
    float aa = max(max(fwidth(p.x), fwidth(p.y)), 1e-5);

    // 3. アーリーアウト
    if (any(saturate(st) != st)) return _BackColor;

    // 4. 位相の決定
    // 5. グリッド探索
    // 6. 合成
}
```

---

## 2. `fwidth` は必ず分岐の前に（最重要の落とし穴）

**微分（`fwidth` / `ddx` / `ddy`）は 2x2 ピクセルクアッド単位で評価される。**
クアッド内でピクセルごとに実行パスが分かれると、微分の値は未定義になる。

```hlsl
// ✗ 悪い例 — エリア境界でノイズが出る
if (any(saturate(st) != st)) return _BackColor;
float aa = fwidth(p.x);            // ← 境界のクアッドでは一部のピクセルが return 済み

// ✗ さらに悪い — ループ内
for (...) { float aa = fwidth(p.x); }

// ✓ 正しい — 分岐に入る前、全ピクセルが通る場所で取る
float aa = max(max(fwidth(p.x), fwidth(p.y)), 1e-5);
if (any(saturate(st) != st)) return _BackColor;
```

`max(..., 1e-5)` はゼロ除算とゼロ幅 smoothstep を防ぐガード。

**症状**: 描画エリアの縁だけに 1px のちらつき・黒線が出る → まずこれを疑う。

---

## 3. アーリーアウトは「UV 空間」で判定する

仮想座標の AABB で判定するより、正規化済みの `st` で判定する方が安い。

```hlsl
if (any(saturate(st) != st)) return _BackColor;
```

`saturate` は 1 命令、比較も 1 命令。`st.x < 0 || st.x > 1 || ...` の 4 分岐より速い。

`_Region` は実測 AABB に Margin を足したものなので、
**`st ∈ [0,1]` の外 = 点が絶対に存在しない領域** が保証されている。

---

## 4. 位相の決定

```hlsl
float phaseCount = _Bake.x;
float loopSec    = phaseCount / 60.0;               // 元コードの 60fps 換算での 1 周時間
float phaseF     = frac(_Time.y * _Speed / loopSec) * phaseCount;
uint  phase      = (uint)min(floor(phaseF), phaseCount - 1.0);

uint cellBase  = phase * gx * gy;
uint pointBase = phase * (uint)_Bake.y;
```

- **`frac` でループさせる**ので、`_Time.y` がどれだけ大きくなっても破綻しない
- `min(..., phaseCount - 1)` は `frac` が浮動小数誤差で 1.0 を返す縁を潰すガード
- `loopSec` を元コードの fps で正規化しておくと、`_Speed = 1.0` が「元と同じ速さ」になる

**位相は補間せずスナップする。** 元コードと同じ刻み数（Biometory は 320）なら体感差はない。
補間しようとすると、セル順に並べ替えた時点で点の対応が失われているので実現できない。

---

## 5. グリッド探索ループ

```hlsl
float  R  = min(_PointSize, _Grid.z * 0.5);
float2 gf = (p - _Region.xy) * _Grid.w - 0.5;
int2   c0 = (int2)floor(gf);

float trans = 1.0;

[unroll]
for (int oy = 0; oy < 2; ++oy)
[unroll]
for (int ox = 0; ox < 2; ++ox)
{
    int2 c = c0 + int2(ox, oy);
    if (c.x < 0 || c.y < 0 || c.x >= (int)gx || c.y >= (int)gy) continue;

    float4 cd    = FetchIndexed(_CellTex, cellBase + (uint)c.y * gx + (uint)c.x);
    uint   head  = pointBase + (uint)(Decode16(cd.rg) * 65535.0 + 0.5);
    uint   count = (uint)min(cd.b * 255.0 + 0.5, _MaxPerCell);

    [loop]
    for (uint n = 0; n < count; ++n)
    {
        float4 pd = FetchIndexed(_PointTex, head + n);
        float2 q  = _Region.xy + float2(Decode16(pd.rg), Decode16(pd.ba)) * _Region.zw;

        float dist = length(p - q);
        float a    = _PointAlpha * smoothstep(R, R - max(aa, R * 0.35), dist);
        trans *= 1.0 - a;
    }
}
```

### 属性指定の使い分け

| | 用途 |
|---|---|
| `[unroll]` | 外側 2x2。**回数が定数**なので完全展開してループオーバーヘッドと分岐を消す |
| `[loop]` | 内側。回数が実行時可変なので展開できない。明示しないとコンパイラが unroll を試みて**コンパイル時間が爆発する** |

**`[loop]` の明示を忘れると、シェーダーのコンパイルが数分〜フリーズする。**

### `+ 0.5` の丸め

`cd.b * 255.0` は本来整数だが浮動小数の往復で 124.9997 のような値になる。
`+ 0.5` してから切り捨てることで正しい整数に戻す。`Decode16` の側も同様。

---

## 6. 重ね塗りの再現 — `min_dist` ではなく透過率の積

元スケッチは `stroke(w, 96)` = アルファ 96/255 の点を 10000 個**重ねて**描く。
密集部ほど白く飽和していくのがこのスケッチの見た目の本体。

```hlsl
// ✗ よくある実装 — 最近傍距離だけを見る。密集部の飽和が再現できない
min_dist = min(min_dist, dist);

// ✓ 透過率の積 — 元の重ね塗りと数学的に等価
trans *= 1.0 - a;
...
float coverage = 1.0 - trans;
return lerp(_BackColor, _Color, coverage);
```

`trans` は「ここまでの点をすべて通り抜けた光の割合」。
アルファブレンド `dst = dst*(1-a) + src*a` を N 回繰り返した結果と一致する。

### 副次的な利点

- **順序に依存しない**（積は可換）。セル順に並べ替えて元の `i` の順序が壊れていても正しい
- **半径外の点は寄与 0**（`a = 0` → `trans *= 1`）なので、2x2 セルしか見なくてもセル境界に継ぎ目が出ない

---

## 7. 縮小時のエイリアシング対策

```hlsl
float a = _PointAlpha * smoothstep(R, R - max(aa, R * 0.35), dist);
```

- `aa` = 1 ピクセルが仮想座標で何単位ぶんか（`fwidth`）
- 通常サイズでは `R * 0.35` が効いて固定のソフトエッジ
- **縮小すると `aa` が大きくなり、フェード幅が半径を超える** → 点が自然に減光する

これで「小さくすると点がちらつく」問題を緩和している。
（完全な解決にはスーパーサンプリングが要るが、負荷に見合わない）

**`smoothstep(edge0, edge1, x)` の edge0 > edge1 という順序**に注意。
`dist = R` で 0、`dist = R - width` で 1 になる。

---

## 8. UV オフセット / スケール

モデルの任意の位置に貼るための変換。

```hlsl
float2 st = (i.uv - _AreaOffset.xy) / _AreaScale.xy;
```

- `_AreaOffset` = 描画エリアの左下 UV
- `_AreaScale` = 描画エリアの UV 上のサイズ
- **X と Y を別々にスケールできる**よう Vector で持つ（縦横比の調整用）

`_FlipY` は p5 キャンバスが Y 下向きなのでデフォルト ON。

```hlsl
if (_FlipY > 0.5) st.y = 1.0 - st.y;
```

**uniform 分岐なのでワープ内で分岐が分かれず、コストはゼロ。**
ピクセルごとに変わる値での分岐と混同しないこと。

---

## 9. パス設定

```
Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" "PreviewType"="Plane" }
Blend [_SrcBlend] [_DstBlend]
ZWrite Off
Cull [_Cull]

#pragma target 3.5              // uint 演算・tex2Dlod に必要
#pragma multi_compile_instancing
```

VRChat 向けなら以下も必須:

```hlsl
struct appdata { ... UNITY_VERTEX_INPUT_INSTANCE_ID };
struct v2f     { ... UNITY_VERTEX_OUTPUT_STEREO };

v2f vert(appdata v) {
    v2f o;
    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_INITIALIZE_OUTPUT(v2f, o);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
    ...
}
```

ブレンドモードを Enum で露出させておくと、加算合成（`One`/`One`）に切り替えられる。

---

## 10. 周期が取れなかった場合（ベイクなし版）

[01-periodicity.md](01-periodicity.md) で有限周期が取れなかったときの妥協案。
`overview.md` の ①②④ に相当する。

```hlsl
// ① アーリーアウト（AABB は事前にオフラインで実測しておく）
if (any(saturate(st) != st)) return _BackColor;

// ② ステップ間引き — 計算量が 1/STEP になる代わりに点が疎になる
const float STEP = 2.0;
for (float i = 0.0; i < 10000.0; i += STEP) { ... }

// ④ t 非依存の項を 1D テーブルに逃がす（i だけの関数を前計算）
float2 pre = tex2Dlod(_PreTex, ...).xy;   // 例: y, e, cos(e)*9
```

**ただし ② は点密度が落ちて見た目が変わる。**
Biometory では周期が取れたので ② を採用せず、全 10000 点を保持した。
**「間引かずに済ませられないか」を先に検討すること。**

---

## 次に読む

→ [05-verification.md](05-verification.md)
