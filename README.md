# Blend Scene Importer

Importa i file `.blend` direttamente in Unity: Blender (in background) calcola la scena e Unity la ricostruisce con mesh, istanze, luci, camere, spline e materiali. Non serve esportare FBX.

Funziona anche nella direzione opposta: **esporta da Unity verso `.blend` e/o FBX**, mantenendo le istanze e la stessa conversione degli assi (vedi *Export Unity → Blender / FBX*).

- **Unity**: 2022.3 o successivo (testato sulle API di Unity 6.x).
- **Blender**: 4.3 o successivo, **5.3 consigliato**. Deve essere installato su ogni macchina che importa i `.blend`, CI compresa.
- **Pipeline**: URP, HDRP e Built-in, riconosciuta in automatico. Lo shader con colori vertice richiede URP 17+ (Unity 6) oppure Built-in.

## Installazione

1. Aggiungi il package in uno di questi modi:
   - **Da GitHub**: *Window → Package Manager → + → Install package from git URL…* e incolla
     ```
     https://github.com/Vittix/blend-scene-importer.git#v1.4.0
     ```
     In alternativa aggiungi a `Packages/manifest.json`:
     ```json
     "com.blendscene.importer": "https://github.com/Vittix/blend-scene-importer.git#v1.4.0"
     ```
     Il tag dopo `#` fissa la versione, così tutto il team usa la stessa. Per aggiornare basta cambiarlo. Senza tag segui l'ultima versione di `main`.
   - **Da disco**: copia la cartella dentro `Packages/` del progetto (embedded package), oppure usa *Package Manager → + → Add package from disk…* e scegli `package.json`.
2. *Edit → Preferences → Blend Scene Importer*: controlla che Blender sia stato trovato. Se non lo trova, indica il percorso di `blender.exe`.
3. *Edit → Project Settings → Blend Scene Importer*: con **Use for all .blend files** (attivo di default) i nuovi `.blend` usano questo importer. Per quelli già presenti: *Switch all .blend files to Blend Scene Importer*, oppure tasto destro → *Blend Scene Importer → Use Blend Scene Importer*.
4. Opzionale: installa **Splines** (`com.unity.splines` 2.x) per ottenere anche i componenti `SplineContainer`.

## Cosa viene importato

| Blender | Unity |
|---|---|
| Gerarchia, transform, empty | GameObject (conversione Z-up → Y-up, mano destra → sinistra, come la pipeline glTF) |
| Mesh con **modificatori** e **Geometry Nodes** applicati | `Mesh` con normali custom, UV (fino a 8), tangenti MikkTSpace, colori vertice, un submesh per slot materiale |
| Attributi con nome (es. scritti dai GN) | Canali UV liberi come `Vector4` (da UV2 in su; UV1 resta libera per le lightmap). La mappa nome → canale è nel Report |
| Istanze GN / collection instance / particelle / instancing su vertici e facce | GameObject figli, oppure `BlendInstancedRenderer` (GPU instancing) sopra la soglia configurabile |
| Luci Point / Spot / Sun / Area (+ temperatura colore, esposizione) | `Light` con intensità convertite (vedi sotto). Area: Rectangle/Disc, baked in URP/Built-in |
| Camere (prospettiche e ortografiche) | `Camera` fisica (focale, sensore, gate fit, shift). Create disattivate di default |
| Curve Bezier / Poly / NURBS, curve dei GN | `BlendSplineData` (sempre) + `SplineContainer` (se è installato Splines) |
| Principled BSDF con texture | Lit della pipeline attiva: base, metallic/roughness → mask, normal map, emission, alpha clip/blend, doppia faccia |
| Base Color × Color Attribute (Vector Math / Mix Multiply) | Shader incluso **`BlendScene/Lit Vertex Color`**: in URP 17+ il forward pass deriva da quello del Lit di URP (Forward+, APV, lightmap, foveated rendering Quest), con ombre, depth, normali, meta e motion vectors presi dal Lit stesso |
| Custom properties | `BlendObjectInfo` (valori JSON) + convenzioni (vedi sotto) |
| Input esposti dei modificatori GN | Modificabili nell'Inspector (tab **Geometry Nodes**) → Apply → Blender ricalcola |

## Export Unity → Blender / FBX

*Tools → Blend Scene → Export to Blender or FBX…*, oppure tasto destro nella Hierarchy → *Blend Scene → Export Selection…*

- **Cosa esporta**: la selezione (anche un prefab scelto nel Project), la scena attiva o tutte le scene aperte. Oggetti inattivi, luci, camere, materiali e LOD (solo LOD0 oppure tutti) sono opzionali.
- **Oggetti esclusi**:
  - con *Skip Empty Objects* (attivo di default) restano fuori i GameObject che non hanno niente da esportare sotto di sé, come UI, manager, trigger e gruppi vuoti; gli oggetti con proprietà in `BlendObjectInfo` vengono tenuti;
  - gli oggetti nascosti dell'editor, come `Unity-RecorderSessions` del Recorder, non vengono mai esportati.
- **Assi**: viene applicata l'inversa esatta della conversione dell'import (Unity `(x, y, z)` → Blender `(-x, -z, y)`), quindi Blender → Unity → Blender restituisce la stessa scena. Le luci e le camere mantengono la direzione.
- **Istanze mantenute**:
  - le mesh condivise da più renderer diventano **linked duplicates** (un solo datablock mesh);
  - i prefab e i modelli (FBX, `.blend`) senza override diventano **Collection Instances**, con una collection per prefab in `_UnityPrefabs` esclusa dal view layer. I prefab annidati restano annidati;
  - i gruppi `BlendInstancedRenderer` diventano linked duplicates, oppure, sopra la soglia *GN Instances From* (default 500), un setup **Geometry Nodes** con le matrici esatte di ogni istanza.
- **Materiali**: URP Lit/Simple Lit, HDRP Lit, Standard e `BlendScene/Lit Vertex Color` diventano Principled BSDF: base map × colore, tiling/offset (nodo Mapping), metallic/smoothness (mask map oppure alpha dell'albedo), normal map, emissione, alpha clip/blend, doppia faccia, colore vertice. Le texture vengono copiate dal file sorgente quando possibile, altrimenti lette dalla GPU, quindi vanno bene anche quelle compresse o senza Read/Write. Le normal map BC5/DXT5nm vengono ricostruite in RGB.
- **Luci**: conversione inversa di quella dell'import (unità URP/Built-in, oppure lumen/lux/candela/EV100 di HDRP), temperatura colore compresa.
- **Mesh**: vertici risaldati lungo le cuciture UV, normali custom, fino a 8 UV, colore vertice `Col`. Con *Join Triangles To Quads* (attivo di default) i quad vengono ricostruiti senza alterare le normali.
- **Custom properties**: le proprietà di `BlendObjectInfo` più `unity_tag`, `unity_layer` e `unity_static`. Al reimport in Unity vengono riapplicate automaticamente.
- **FBX**: viene scritto da Blender a partire della stessa scena.
  - Preset **Unity**: Forward −Z, Up Y, *Apply Transform* e scala *FBX All*. Le mesh arrivano in Unity con scala 1 e **senza rotazioni di −90°**.
  - Preset **DCC**: FBX standard per Maya, Max o Blender.
  - In entrambi i casi le istanze restano mesh condivise nel file. Le istanze Geometry Nodes vengono convertite in linked duplicates, perché l'FBX non le supporta.

- **Skinned mesh** (opzione *Skinned Meshes*):
  - **Skip**, il default: le skinned mesh vengono saltate insieme alle loro ossa e alle gerarchie che contengono solo il rig. Gli oggetti attaccati alle ossa, come le armi, restano;
  - **Bind Pose** e **Current Pose**: le skinned mesh vengono esportate come mesh statiche, nella posa di bind oppure in quella attuale dell'editor.

Limiti: ossa, blend shape, terrain, animazioni e occlusion map non vengono esportati. L'export funziona solo in Edit mode.

## Shader custom (Shader Graph)

Gli shader del progetto si registrano come **profili** in *Project Settings → Blend Scene Importer → Shader profiles*. Le impostazioni sono salvate in `ProjectSettings/`, quindi vanno nel version control e valgono per tutto il team. Un profilo dice quali proprietà dello shader corrispondono a base color/texture, metallic, smoothness (texture e canale), normal, emissione (texture, colore, intensità), alpha clip e culling.

Sono già inclusi i preset per **RetroUberShader**, **RetroUberShaderPulsing** e **RetroUberShaderCharacter**. Con *Check shaders* verifichi che il progetto li trovi.

**Import (Blender → Unity)**
- Lo shader si sceglie, in ordine di priorità:
  1. dalla custom property `unity_shader` sul materiale Blender (es. `Shader Graphs/RetroUberShaderCharacter`);
  2. dal campo *Shader* nella tab Materials dell'importer;
  3. dal *Default import shader* nelle Project Settings.
- La mask di Blender (metallic in R, smoothness in A) va direttamente in `_MetalTexture`. Per Character, che legge smoothness da una texture separata nel canale R, il canale viene estratto in automatico.
- Se lo shader moltiplica texture × valore, i valori vengono messi a 1 quando c'è la texture. Se la texture di default è nera (Character), senza texture viene assegnata una texture bianca, altrimenti il valore non avrebbe effetto.
- Le custom property del materiale Blender che iniziano con `_` vengono scritte sul materiale Unity con lo stesso nome, per esempio `_Color_Bits = [5, 6, 5]`, `_SnapVertex = 1`, `_Snaps_Per_Unit = 64`, `_Saturation`.

**Export (Unity → Blender)**
- I materiali con uno shader profilato vengono letti tramite il profilo: texture e canali diventano nodi Separate Color / Math con la stessa formula dello shader, e il Point sampler diventa *Closest*.
- Tutte le altre proprietà float, vector e colore (retro, snapping, blood, flash…) diventano custom property del materiale Blender insieme a `unity_shader`. Al reimport tornano identiche.

Note:
- Gli shader Retro non leggono i colori vertice. Se un materiale Blender usa Color Attribute (come il trim sheet di L02), il Report lo segnala.
- La soglia di alpha clip dei Retro si chiama `_AlphaClip`, lo stesso nome che URP usa per l'interruttore *Alpha Clipping* quando *Allow Material Override* è attivo: con soglie sotto 0,5 il clipping potrebbe disattivarsi. Il Report lo segnala.

## Scegliere cosa importare (tab Hierarchy)

La tab **Hierarchy** dell'importer mostra tutti gli oggetti del file Blender, anche quelli esclusi, con una casella per ognuno.
- **Escludere un oggetto**: togli la spunta. Vengono esclusi l'oggetto e tutti i suoi figli; la lista finisce in `excludedObjects`.
- **Exclude By Name**: esclude per nome con i caratteri jolly `*` e `?`, senza distinzione tra maiuscole e minuscole. Per esempio `Unity-RecorderSessions*` oppure `Adaptive Probe Volume*`.
- **Skip Empty Objects**: lascia fuori empty e armature senza niente di importato sotto. Gli empty con custom property restano.
- **Anteprima**: in alto vedi quanti oggetti verranno importati. Le righe in grigio indicano *excluded*, *pattern*, *empty* o *hidden*. Con la barra di ricerca trovi un oggetto per nome e vedi il suo percorso.
- **Applicare**: le modifiche hanno effetto con **Apply**. Gli oggetti esclusi non vengono neanche processati in Blender, quindi l'import è anche più veloce.
- **Object Info Components**: decide dove aggiungere `BlendObjectInfo`.
  - **Custom Properties**, il default: solo sugli oggetti con custom property che non sono già state applicate. `unity_tag`, `unity_layer`, `unity_static`, `unity_active` e `unity_collider` vengono applicate direttamente al GameObject e non servono più.
  - **None**: nessun componente.
  - **All**: su tutti gli oggetti.
  - I postprocessor che leggono le proprietà con `WithProperty` hanno bisogno del componente.

## Geometry Nodes dall'Inspector

Seleziona il `.blend` e apri la tab **Geometry Nodes**: trovi tutti gli input esposti (float, int, bool, vettori, colori, stringhe, menu), raggruppati per oggetto e modificatore. Spunta un input per sovrascriverlo e premi **Apply**: Unity rilancia Blender con i nuovi valori. Il file `.blend` non viene modificato. Gli override sono salvati nel `.meta` del `.blend`, quindi finiscono nel version control.

## Materiali

- I materiali e le texture sono **sub-asset** del `.blend`. Le texture vengono compresse in base alla piattaforma attiva: ASTC su Android/iOS/Quest, BC/DXT su desktop.
- Il filtro *Closest* di Blender diventa `Point` e l'Extension diventa Wrap Mode.
- Tab **Materials**: puoi rimappare ogni materiale Blender su un materiale del progetto, oppure usare **Extract Materials…** per avere file `.mat` modificabili.
- **Search and Remap** (tab Materials): usa i materiali `.mat` già presenti nel progetto al posto di quelli generati.
  - **Search Folder**: la cartella in cui cercare, sottocartelle comprese. Se la lasci vuota, la ricerca copre tutto il progetto.
  - **Corrispondenza**: per i `.blend` esportati da Unity con questo package viene usato il materiale di origine esatto (il GUID è salvato nella custom property `unity_material`). Per gli altri materiali conta il nome, senza distinzione tra maiuscole e minuscole e ignorando il suffisso `.001` di Blender.
  - **Replace Existing Remaps**: se è disattivato, vengono riempiti solo gli slot ancora vuoti.
  - Le rimappature vengono salvate nel `.blend.meta`, quindi vanno nel version control e restano valide a ogni reimport. Alla fine una finestra mostra i materiali non trovati e quelli con più candidati.
- I grafi che non vengono riconosciuti usano il colore *Viewport Display* e compaiono nel Report.

## Luci: conversione

| Pipeline | Point / Spot | Sun | Area |
|---|---|---|---|
| Built-in / URP | `P / (4π²)` | `S / π` | `P / (π² · A)` (solo baked) |
| HDRP (unità fisiche, 683 lm/W come l'exporter glTF di Blender) | `683 · P` lumen | `683 · S` lux | `683 · P` lumen |

P = potenza in Watt, S = Strength del Sun, A = area in m². Nell'Inspector ci sono moltiplicatori per tipo (*Point/Spot*, *Sun*, *Area*) per tarare il risultato contro un render di riferimento. Se la luce non ha un Custom Distance, il range viene calcolato dall'intensità.

## Custom properties → Unity

| Proprietà sull'oggetto Blender | Effetto |
|---|---|
| `unity_tag` = "Prop" | Tag (deve esistere nel Tag Manager) |
| `unity_layer` = "Environment" o numero | Layer |
| `unity_static` = 1 | Tutti gli Static Editor Flags |
| `unity_collider` = "mesh" / "convex" / "box" / "none" | Collider per singolo oggetto |
| `unity_active` = 0 | GameObject disattivato |
| `unity_id` = "..." | ID stabile salvato in `BlendObjectInfo.blenderId` |

Tutte le altre proprietà si leggono da codice:

```csharp
var info = go.GetComponent<BlendScene.BlendObjectInfo>();
int hp = info.GetInt("health", 100);
```

## Estendere l'import (postprocessor)

Per logica specifica del progetto basta una classe in una qualsiasi assembly Editor: viene trovata in automatico.

```csharp
using BlendScene.Editor;
using UnityEngine;

class SpawnPoints : IBlendScenePostprocessor
{
    public int Order => 0;
    public void OnPostprocess(BlendSceneImportArgs args)
    {
        foreach (var (go, info) in args.WithProperty("spawn"))
            go.AddComponent<MySpawnPoint>().team = info.GetInt("spawn");
    }
}
```

## Note per la produzione

- **Mantieni stabili i nomi degli oggetti**: sono la chiave dei riferimenti nelle scene e nei prefab Unity. Rinominare un oggetto in Blender equivale a crearne uno nuovo.
- Gli oggetti **nascosti nel viewport** vengono importati disattivati. Quelli con la **telecamera spenta** (*Disable in Renders*) vengono saltati, ed è configurabile. Le collection **escluse** dal View Layer non vengono importate, ma restano disponibili come sorgenti per le istanze GN.
- Per default i modificatori sono valutati con le impostazioni **Viewport**. *Use Render Settings* usa visibilità e livelli di Render.
- Se un `.blend` usa più scene, sceglile dal menu **Scene** nell'Inspector.
- Le texture e i `.blend` linkati che stanno dentro `Assets/` sono dipendenze: se cambiano, Unity reimporta. Lo stesso vale se cambia l'eseguibile di Blender.
- Gli script Python dentro il `.blend` (driver Python) sono **disabilitati** di default. Si attivano con *Allow Blender Scripts*.
- Debug: *Project Settings → Keep temp files* conserva in `Library/BlendSceneImporter/<guid>/` il manifest, i buffer, le texture e `blender.log`.

## Limiti della v1

- Armature, skinning, shape key e animazioni non vengono importati: le mesh deformate arrivano nella posa del frame scelto.
- Point cloud, Gaussian splat, volumi e grease pencil vengono saltati, con un avviso.
- I nodi shader complessi (procedurali, Bump da height map, Mix generici) non vengono "cotti" in texture: si usa il valore costante e viene segnalato.
- Le NURBS vengono approssimate con nodi Auto Smooth. UDIM non è supportato.
- Lo shader con colori vertice non è disponibile in HDRP: lì si usa HDRP/Lit e i colori vertice vengono ignorati.

## Struttura

```
BlenderScripts~/blendscene_export.py           Blender → Unity (gira dentro Blender)
BlenderScripts~/blendscene_unity_to_blend.py   Unity → Blender / FBX (gira dentro Blender)
Editor/                                importer, builder, inspector, impostazioni
Editor/Export/                         exporter Unity → Blender / FBX e relativa finestra
Editor/Splines/                        integrazione com.unity.splines (compilata solo se presente)
Runtime/                               componenti (BlendObjectInfo, BlendInstancedRenderer, BlendSplineData) + shader
Tools~/                                QA: scena di prova, export da riga di comando, validazione geometrica
```

### QA dell'exporter senza Unity

```bash
blender -b --python Tools~/make_test_scene.py -- /tmp/qa/test.blend
blender -b --python Tools~/run_export.py      -- /tmp/qa/test.blend /tmp/qa/out
blender -b --python Tools~/validate.py        -- /tmp/qa/test.blend /tmp/qa/out
```

Round-trip Unity → Blender (simula l'output del C# e confronta il `.blend` ricostruito e l'FBX con l'originale):

```bash
blender -b --python Tools~/roundtrip_test.py -- /tmp/qa/test.blend /tmp/qa/rt --fbx-preset unity
```

`validate.py` confronta, nello spazio mondo, posizioni dei vertici, origini, orientamento di luci e camere, istanze GN, verso dei triangoli, tangenti e handle Bezier con i dati valutati da Blender.
