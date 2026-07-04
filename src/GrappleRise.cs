using System.Collections.Generic;
using UnityEngine;

// GRAPPLE RISE — a one-tap grapple-SWING tower climber. You are a neon grappler hanging from a
// glowing HOOK by a taut tether, swinging like a pendulum. Your ONE input (tap / click / Space /
// touch) = RELEASE: let go at the top of your up-and-over swing to fling yourself upward, auto-
// grabbing a higher hook. Time the release at the pendulum's SWEET SPOT and you launch high enough
// to SKIP two or three hooks at once (a CHAIN); release too early or too late and you barely climb.
// A rising energy TIDE floods the shaft from below and accelerates with altitude — clean rhythm
// outclimbs it, sloppy timing gets swallowed. HEIGHT is the score.
//
// Distinct from the studio's other three tower climbers:
//   * sky-hopper   = STEER-only auto-bounce on static platforms (momentum jump).
//   * crumble-tower= RUN + manual JUMP on collapsing floors.
//   * wall-leap    = TIMING a wall-KICK to ricochet between two walls.
//   GRAPPLE RISE   = TIMING a pendulum RELEASE — swing physics, not jump/steer/kick. The skill is
//                    reading the arc and letting go at the up-and-over apex.
//
// Studio identity (built fresh, not a clone):
//   * SWEET RELEASE: the tether/core glows blue -> GOLD -> red across the swing; releasing on the
//     GOLD up-and-over window = PERFECT (a tall launch that skips 3 hooks).
//   * SWING CHAIN: consecutive PERFECT releases climb a rising pentatonic scale + score multiplier.
//   * SURGE: a 5-PERFECT chain ignites SURGE = score x2 + one-hook-taller launches + golden bloom +
//     widened view; any sloppy release snuffs it.
//   * THE RISING TIDE: floods from below, ramps with altitude. Perfect swings pull away; sloppy
//     ones get engulfed. "one more" is your own best.
//
// Accessibility: the tide opens far below with a warm-in delay; EVERY release climbs at least one
// hook so a beginner survives while learning the window; lethal only when the tide engulfs you; the
// first manual tap takes control with a fresh gentle run.
//
// 100% code-generated for reliable WebGL with engine-code stripping disabled: NO Rigidbody / NO
// colliders. The swing is a real integrated pendulum (for feel + a skill-timed readout); the launch
// is a deterministic SCRIPTED parabolic flight to a chosen hook (always lands, autopilot-friendly).
// Every hit test is arithmetic. Juice supplies strip-safe FX/BGM. The default scene camera/light are
// stripped and rebuilt so we never double-light or shoot the wrong camera.
public class GrappleRise : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__GrappleRise");
        go.AddComponent<GrappleRise>();
        DontDestroyOnLoad(go);
    }

    // ---- swing / pendulum tuning ----
    const float ROPE   = 1.75f;   // tether length (anchor to grappler)
    const float PG     = 20f;     // pendulum gravity constant
    const float AMAX   = 1.2f;    // swing amplitude (radians from straight-down)
    const float SWING_W0 = 3.72f; // angular velocity kick on attach (sets amplitude ~AMAX)
    const float WIN_LO = 0.40f;   // release window opens at this angle (upswing toward swingDir)
    const float WIN_HI = 0.95f;   // release window closes here
    const float RR     = 0.42f;   // grappler radius for tide overlap tests

    // ---- shaft / anchors ----
    const float DY     = 3.0f;    // vertical spacing between hooks
    const float XAMP   = 2.15f;   // horizontal spread of the hook column
    const int   AHEAD  = 7;       // hooks kept spawned above the current one
    const int   BEHIND = 3;       // hooks kept below before culling

    // ---- launch: hooks climbed per release grade (+1 in SURGE) ----
    const int   N_PERFECT = 3;
    const int   N_GOOD    = 2;
    const int   N_SLIP    = 1;
    const int   SURGE_NEED = 5;   // perfect chain to ignite SURGE

    // ---- rising tide ----
    const float TIDE_START = -16f;
    const float TIDE_MIN   = 1.2f;
    const float TIDE_MAX   = 4.8f;
    const float TIDE_RAMP  = 300f;
    const float DANGER_GAP = 7.5f;

    const float SCORE_PER_UNIT = 6f;

    enum State { Swing, Fly, Over }
    State state = State.Swing;

    // -------------------------------------------------------------- entities
    class Anchor { public Transform root; public Transform ring; public Material glow; public int idx; public float ax, ay; }
    class Orb { public Transform tr; public Material mat; public float y, x; public bool live; }
    class Ghost { public Transform tr; public Material mat; public float life; }

    readonly List<Anchor> anchors = new List<Anchor>();
    readonly List<Orb>    orbs    = new List<Orb>();
    readonly List<Ghost>  ghosts  = new List<Ghost>();

    // -------------------------------------------------------------- scene refs
    Transform cam; Camera camComp;
    Transform grappler, body, core; Material bodyMat, coreMat;
    Transform tether; Material tetherMat;
    Transform spireL, spireR;
    Transform tideRoot; Material tideTopMat;
    Light sun;
    TextMesh hudScore, hudBest, comboText, banner, dbg, hint;
    Transform chargeFill, chargeBack, dangerTint, surgeTint;
    Material chargeMat;

    // -------------------------------------------------------------- run state
    int   curIdx;                 // hook we're swinging from
    int   swingDir = 1;           // +1/-1: side the pendulum swings up toward
    float a, aVel;                // pendulum angle (0 = straight down, + = toward swingDir) + ang. vel.
    float px, py;                 // grappler world position
    float flyT, flyFromX, flyFromY, flyToX, flyToY, flyArc; int flyTarget; float flyDur;

    float maxY, runTime;
    int   score, bonusScore, comboC, longestChain;
    bool  surge; float surgeFlash;
    float tideY, tideSpeed;
    int   perfects, slips, orbGrab, skips;

    // input
    bool ptrDown, ptrWasDown, tapQueued;
    bool attract = true; float attractCd;

    // camera / hud
    float camY, camVel2; Vector3 camVel; float shakeT;
    float halfH = 5f, halfW = 8f, hudScale = 1f;
    const float HUD_Z = 7f, FOV = 58f;
    bool showDbg; float fps, bannerTimer, overTimer;
    string lastGrade = "-";

    int nextSpawnIdx;

    // ================================================================ boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere") Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("grapplerise_best", 0);

        BuildEnvironment();
        BuildCamera();
        BuildBackground();
        BuildGrappler();
        BuildTide();
        BuildHud();
        ResetRun(true);
    }

    int best;

    // ================================================================ materials
    static Material Mat(Color c, float metallic, float smooth, float emi)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emi > 0f && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    // Full-bright unlit (Sprites/Default is always present in the WebGL build; URP/Unlit is stripped).
    static Material MatUnlit(Color c)
    {
        var sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
        var m = new Material(sh) { color = c };
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        return m;
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    // ================================================================ environment
    void BuildEnvironment()
    {
        sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.86f, 0.9f, 1f);
        sun.intensity = 1.08f;
        sun.transform.rotation = Quaternion.Euler(40f, 28f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.24f, 0.30f, 0.54f);
        RenderSettings.ambientEquatorColor = new Color(0.13f, 0.16f, 0.34f);
        RenderSettings.ambientGroundColor  = new Color(0.05f, 0.05f, 0.14f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.05f, 0.06f, 0.15f);
        RenderSettings.fogStartDistance = 22f;
        RenderSettings.fogEndDistance = 105f;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.035f, 0.045f, 0.12f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 280f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 2f, -CamDist());
        cam.LookAt(new Vector3(0f, 4f, 0f));
    }

    // ================================================================ background spires (parallax)
    void BuildBackground()
    {
        spireL = BuildSpireColumn(-1);
        spireR = BuildSpireColumn(+1);
    }

    Transform BuildSpireColumn(int sd)
    {
        var root = new GameObject(sd < 0 ? "SpireL" : "SpireR").transform;
        // a tall dark tower flank with faint emissive window strips = neon spire silhouette
        var slab = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(slab);
        slab.transform.SetParent(root, false);
        slab.transform.localScale = new Vector3(2.4f, 620f, 3.2f);
        slab.transform.localPosition = new Vector3(sd * 6.4f, 0f, 7f);
        slab.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.08f, 0.09f, 0.19f), 0.2f, 0.35f, 0.04f);

        for (int i = 0; i < 26; i++)
        {
            var w = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(w); w.name = "Win";
            w.transform.SetParent(root, false);
            w.transform.localScale = new Vector3(0.34f, 0.5f, 0.14f);
            float yy = -30f + i * 2.6f;
            var col = (i % 4 == 0) ? new Color(0.2f, 0.85f, 1f) : new Color(0.35f, 0.4f, 0.72f);
            w.transform.localPosition = new Vector3(sd * (6.4f - 1.7f), yy, 5.35f);
            w.GetComponent<Renderer>().sharedMaterial = MatUnlit(col * 0.7f);
        }

        // faint far pillars for extra depth
        for (int i = 0; i < 4; i++)
        {
            var p = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(p); p.name = "FarPillar";
            p.transform.SetParent(root, false);
            p.transform.localScale = new Vector3(0.6f, 620f, 0.6f);
            p.transform.localPosition = new Vector3(sd * (9f + i * 1.8f), 0f, 15f + i * 5f);
            p.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.07f, 0.08f, 0.17f), 0.1f, 0.25f, 0.05f);
        }
        return root;
    }

    // ================================================================ grappler
    void BuildGrappler()
    {
        // tether first (drawn under the body)
        var tg = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(tg); tg.name = "Tether";
        tg.transform.localScale = new Vector3(0.07f, 1f, 0.07f);
        tetherMat = MatUnlit(new Color(0.6f, 0.9f, 1f));
        tg.GetComponent<Renderer>().sharedMaterial = tetherMat;
        tether = tg.transform;

        grappler = new GameObject("Grappler").transform;
        body = new GameObject("Body").transform; body.SetParent(grappler, false);

        bodyMat = Mat(new Color(0.95f, 0.97f, 1f), 0.35f, 0.55f, 0.14f);
        var shell = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(shell);
        shell.transform.SetParent(body, false);
        shell.transform.localScale = new Vector3(0.78f, 0.78f, 0.78f);
        shell.GetComponent<Renderer>().sharedMaterial = bodyMat;

        // glowing timing core (release-window readout: dim blue -> gold -> red)
        var c = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(c);
        c.transform.SetParent(body, false);
        c.transform.localScale = Vector3.one * 0.5f;
        c.transform.localPosition = new Vector3(0f, 0f, -0.18f);
        coreMat = MatUnlit(new Color(0.3f, 0.8f, 1f));
        c.GetComponent<Renderer>().sharedMaterial = coreMat;
        core = c.transform;

        // a little reaching "claw" on top that grabs the hook
        for (int s = -1; s <= 1; s += 2)
        {
            var h = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(h);
            h.transform.SetParent(body, false);
            h.transform.localScale = new Vector3(0.2f, 0.4f, 0.2f);
            h.transform.localPosition = new Vector3(0.2f * s, 0.42f, 0f);
            h.transform.localRotation = Quaternion.Euler(0f, 0f, -s * 22f);
            h.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.55f, 0.62f, 0.8f), 0.4f, 0.5f, 0.05f);
        }
    }

    // ================================================================ tide
    void BuildTide()
    {
        tideRoot = new GameObject("Tide").transform;

        var body = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(body);
        body.transform.SetParent(tideRoot, false);
        body.transform.localScale = new Vector3(18f, 46f, 9f);
        body.transform.localPosition = new Vector3(0f, -23f, 1.8f);
        body.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.05f, 0.12f, 0.22f), 0.1f, 0.4f, 0.12f);

        // jagged energy crest
        for (int i = 0; i < 13; i++)
        {
            var tooth = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(tooth);
            tooth.transform.SetParent(tideRoot, false);
            float x = -7.2f + i * 1.2f;
            float h = 0.5f + (i % 3) * 0.55f;
            tooth.transform.localScale = new Vector3(1.15f, h, 1.3f);
            tooth.transform.localPosition = new Vector3(x, h * 0.5f, 0.3f);
            var m = MatUnlit(new Color(0.2f, 0.7f + (i % 2) * 0.15f, 1f));
            if (i == 0) tideTopMat = m;
            tooth.GetComponent<Renderer>().sharedMaterial = m;
        }
        // glowing lip strip
        var lip = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(lip);
        lip.transform.SetParent(tideRoot, false);
        lip.transform.localScale = new Vector3(18f, 0.2f, 1.5f);
        lip.transform.localPosition = new Vector3(0f, 0f, 0.15f);
        lip.GetComponent<Renderer>().sharedMaterial = MatUnlit(new Color(0.4f, 0.95f, 1f));
    }

    // ================================================================ HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor, TextAlignment align)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor; t.alignment = align;
        t.transform.SetParent(cam, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    Transform MakeBar(Color c, out Material mat)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(q); q.name = "Bar";
        mat = MatUnlit(c);
        q.GetComponent<Renderer>().sharedMaterial = mat;
        q.transform.SetParent(cam, false);
        q.transform.localRotation = Quaternion.identity;
        return q.transform;
    }

    void BuildHud()
    {
        Material dt;
        dangerTint = MakeBar(new Color(0.85f, 0.08f, 0.06f, 0f), out dt);
        dangerTint.localPosition = new Vector3(0f, 0f, HUD_Z + 1.6f);
        dangerTint.localScale = new Vector3(120f, 80f, 1f);

        Material st;
        surgeTint = MakeBar(new Color(1f, 0.72f, 0.2f, 0f), out st);
        surgeTint.localPosition = new Vector3(0f, 0f, HUD_Z + 1.5f);
        surgeTint.localScale = new Vector3(120f, 80f, 1f);

        Material cb;
        chargeBack = MakeBar(new Color(0.13f, 0.15f, 0.28f, 0.85f), out cb);
        chargeFill = MakeBar(new Color(1f, 0.82f, 0.28f, 1f), out chargeMat);

        hudScore = MakeText(0.085f, Color.white, TextAnchor.UpperLeft, TextAlignment.Left);
        hudBest  = MakeText(0.060f, new Color(0.9f, 0.95f, 1f), TextAnchor.UpperRight, TextAlignment.Right);
        comboText= MakeText(0.13f, new Color(1f, 0.9f, 0.4f), TextAnchor.MiddleCenter, TextAlignment.Center);
        banner   = MakeText(0.12f, Color.white, TextAnchor.MiddleCenter, TextAlignment.Center);
        hint     = MakeText(0.055f, new Color(0.85f, 0.95f, 1f), TextAnchor.MiddleCenter, TextAlignment.Center);
        dbg      = MakeText(0.040f, new Color(0.7f, 1f, 0.75f), TextAnchor.LowerLeft, TextAlignment.Left);
        dbg.gameObject.SetActive(false);

        comboText.text = ""; banner.text = "";
        AdjustHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        const float REF = 7.4f;
        hudScale = Mathf.Clamp(halfW / REF, 0.42f, 1.2f);
        bool portrait = aspect < 0.95f;
        float ix = halfW * (portrait ? 0.96f : 0.93f), topY = halfH * 0.82f;

        hudScore.transform.localPosition = new Vector3(-ix, topY, HUD_Z); hudScore.characterSize = (portrait ? 0.05f : 0.072f) * hudScale;
        hudBest.transform.localPosition  = new Vector3( ix, topY, HUD_Z); hudBest.characterSize  = (portrait ? 0.044f : 0.054f) * hudScale;

        float barW = halfW * 1.94f, barH = halfH * 0.04f, barY = halfH * 0.95f;
        chargeBack.localPosition = new Vector3(0f, barY, HUD_Z); chargeBack.localScale = new Vector3(barW, barH, 1f);
        UpdateChargeBar(barW, barH, barY);

        dbg.transform.localPosition       = new Vector3(-ix, -halfH * 0.28f, HUD_Z); dbg.characterSize = 0.04f * hudScale;
        comboText.transform.localPosition = new Vector3(0f, -halfH * 0.44f, HUD_Z);
        float bannerY = (state == State.Over) ? halfH * 0.06f : halfH * 0.42f;
        banner.transform.localPosition    = new Vector3(0f, bannerY, HUD_Z); banner.characterSize = (portrait ? 0.088f : 0.115f) * hudScale;
        hint.transform.localPosition       = new Vector3(0f, -halfH * 0.66f, HUD_Z); hint.characterSize = (portrait ? 0.042f : 0.055f) * hudScale;
    }

    void UpdateChargeBar(float barW, float barH, float barY)
    {
        float f = surge ? 1f : Mathf.Clamp01((float)comboC / SURGE_NEED);
        chargeFill.localScale = new Vector3(barW * f, barH * 0.72f, 1f);
        chargeFill.localPosition = new Vector3(-barW * 0.5f + barW * f * 0.5f, barY, HUD_Z - 0.02f);
        chargeMat.color = surge ? new Color(1f, 0.55f, 0.15f, 1f)
                                : Color.Lerp(new Color(0.3f, 0.8f, 1f, 1f), new Color(1f, 0.85f, 0.3f, 1f), f);
    }

    // ================================================================ anchors
    Anchor GetAnchor(int idx)
    {
        for (int i = 0; i < anchors.Count; i++) if (anchors[i].idx == idx) return anchors[i];
        return null;
    }

    static float AnchorX(int idx) { return XAMP * Mathf.Sin(idx * 1.7f) * 0.92f; }
    static float AnchorY(int idx) { return idx * DY; }

    Anchor SpawnAnchor(int idx)
    {
        var root = new GameObject("Hook").transform;
        float ax = AnchorX(idx), ay = AnchorY(idx);
        root.position = new Vector3(ax, ay, 0f);

        var node = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(node);
        node.transform.SetParent(root, false);
        node.transform.localScale = Vector3.one * 0.4f;
        var glow = MatUnlit(new Color(1f, 0.85f, 0.35f));
        node.GetComponent<Renderer>().sharedMaterial = glow;

        // ring of small cubes = a hook target that reads clearly + rotates for life
        var ring = new GameObject("Ring").transform; ring.SetParent(root, false);
        int rn = 8;
        for (int i = 0; i < rn; i++)
        {
            var seg = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(seg);
            seg.transform.SetParent(ring, false);
            float ang = i * Mathf.PI * 2f / rn;
            seg.transform.localPosition = new Vector3(Mathf.Cos(ang) * 0.62f, Mathf.Sin(ang) * 0.62f, 0f);
            seg.transform.localScale = new Vector3(0.16f, 0.16f, 0.16f);
            seg.GetComponent<Renderer>().sharedMaterial = MatUnlit(new Color(1f, 0.7f, 0.2f) * 0.85f);
        }

        var an = new Anchor { root = root, ring = ring, glow = glow, idx = idx, ax = ax, ay = ay };
        anchors.Add(an);
        return an;
    }

    void EnsureAnchors()
    {
        int top = curIdx + AHEAD;
        while (nextSpawnIdx <= top) { SpawnAnchor(nextSpawnIdx); nextSpawnIdx++; }
        // cull well below
        for (int i = anchors.Count - 1; i >= 0; i--)
            if (anchors[i].idx < curIdx - BEHIND) { Destroy(anchors[i].root.gameObject); anchors.RemoveAt(i); }
    }

    // ================================================================ run reset
    void ResetRun(bool demo)
    {
        foreach (var an in anchors) if (an.root) Destroy(an.root.gameObject); anchors.Clear();
        foreach (var o in orbs) if (o.tr) Destroy(o.tr.gameObject); orbs.Clear();
        foreach (var g in ghosts) if (g.tr) Destroy(g.tr.gameObject); ghosts.Clear();

        state = State.Swing;
        curIdx = 0; nextSpawnIdx = 0;
        EnsureAnchors();
        var a0 = GetAnchor(0);
        swingDir = (AnchorX(1) >= a0.ax) ? 1 : -1;
        a = 0f; aVel = SWING_W0 * swingDir;
        UpdateSwingPos();

        maxY = py; runTime = 0f;
        score = 0; bonusScore = 0; comboC = 0; longestChain = 0; perfects = 0; slips = 0; orbGrab = 0; skips = 0;
        surge = false; surgeFlash = 0f;
        tideY = TIDE_START; tideSpeed = TIDE_MIN;
        camY = py + 1.7f; shakeT = 0f;
        attract = demo; attractCd = 0.6f;
        overTimer = 0f; bannerTimer = 0f; tapQueued = false;
        lastGrade = "-";
        nextOrbIdx = 3;

        SetAlpha(dangerTint, 0f); SetAlpha(surgeTint, 0f);
        comboText.text = ""; banner.text = "";
        bool portrait = camComp != null && camComp.aspect < 0.95f;
        hint.text = portrait ? "TAP when the core glows GOLD\nto RELEASE & swing higher"
                             : "TAP / SPACE to RELEASE — let go on the GOLD up-swing";
        hudScore.gameObject.SetActive(true); hudBest.gameObject.SetActive(true);

        cam.position = new Vector3(0f, camY, -CamDist());
        cam.rotation = Quaternion.LookRotation(new Vector3(0f, camY + 1.6f, 0f) - cam.position, Vector3.up);
        RefreshHud();
    }

    int nextOrbIdx;

    // ================================================================ update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, 0.05f);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(0.0001f, Time.deltaTime), 0.1f);
        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        ReadInput();

        if (state == State.Over) UpdateOver();
        else UpdatePlaying(dt);

        UpdateGhosts(dt);
        UpdateCamera(dt);
        UpdateFx(dt);
        ptrWasDown = ptrDown;
    }

    void ReadInput()
    {
        ptrDown = Input.GetMouseButton(0) || (Input.touchCount > 0 &&
                  Input.GetTouch(0).phase != TouchPhase.Ended && Input.GetTouch(0).phase != TouchPhase.Canceled);
        bool tap = (ptrDown && !ptrWasDown)
                 || Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.UpArrow)
                 || Input.GetKeyDown(KeyCode.W) || Input.GetKeyDown(KeyCode.Return);
        if (tap)
        {
            if (attract && state != State.Over) ResetRun(false);  // first tap: take control
            else tapQueued = true;
        }
    }

    void UpdatePlaying(float dt)
    {
        runTime += dt;
        EnsureAnchors();

        // ---- rising tide (held for a brief intro so first-timers find the rhythm) ----
        tideSpeed = Mathf.Lerp(TIDE_MIN, TIDE_MAX, Mathf.Clamp01(maxY / TIDE_RAMP));
        float warm = Mathf.Clamp01((runTime - 1.8f) / 2.2f);   // calm intro, then eases in
        tideY += tideSpeed * warm * dt;

        if (state == State.Swing)
        {
            // integrate pendulum
            aVel += -(PG / ROPE) * Mathf.Sin(a) * dt;
            a += aVel * dt;
            if (a > AMAX) { a = AMAX; aVel = -Mathf.Abs(aVel); }
            if (a < -AMAX) { a = -AMAX; aVel = Mathf.Abs(aVel); }
            UpdateSwingPos();
            bool wantRelease = attract ? AttractWantsRelease() : tapQueued;
            tapQueued = false;
            if (wantRelease) Release();
        }
        else if (state == State.Fly)
        {
            // a manual tap made mid-flight is BUFFERED (stays queued) and fires the instant we
            // re-attach, so no input is ever lost to flight time (forgiving "coyote" tap).
            if (attract) tapQueued = false;
            flyT += dt / flyDur;
            float t = Mathf.Clamp01(flyT);
            float u = t * t * (3f - 2f * t);
            px = Mathf.Lerp(flyFromX, flyToX, u);
            py = Mathf.Lerp(flyFromY, flyToY, u) + flyArc * Mathf.Sin(Mathf.PI * u);
            if (flyT >= 1f) Attach();
        }

        if (py > maxY) maxY = py;

        SpawnOrbsAhead();
        UpdateOrbs();

        // ---- death: tide engulf ----
        if (py - RR <= tideY) { Die(); return; }

        score = Mathf.RoundToInt(Mathf.Max(0f, maxY) * SCORE_PER_UNIT) + bonusScore;
        if (score > best) { best = score; PlayerPrefs.SetInt("grapplerise_best", best); PlayerPrefs.Save(); }

        if (runTime > 5f && state != State.Over) hint.text = "";
        UpdateGrapplerTransform(dt);
        RefreshHud();

        if (attract && (runTime > 90f || maxY > 950f)) ResetRun(true);
    }

    void UpdateSwingPos()
    {
        var an = GetAnchor(curIdx);
        if (an == null) return;
        px = an.ax + swingDir * ROPE * Mathf.Sin(a);
        py = an.ay - ROPE * Mathf.Cos(a);
    }

    // ---- the release ----
    void Release()
    {
        // grade by swing angle & direction (only an up-and-over release toward swingDir is PERFECT)
        bool up = aVel * swingDir > 0f;            // rising toward the swing side
        float aa = a * swingDir;                   // angle in the swing-forward sense
        int n; bool perfect = false;
        if (up && aa >= WIN_LO && aa <= WIN_HI) { n = N_PERFECT; perfect = true; lastGrade = "PERFECT"; }
        else if (up && aa > WIN_HI)             { n = N_GOOD; lastGrade = "GOOD"; }
        else if (up && aa < WIN_LO)             { n = N_SLIP; lastGrade = "EARLY"; }
        else                                     { n = N_SLIP; lastGrade = "LATE"; }
        if (surge) n += 1;

        int target = Mathf.Min(curIdx + n, nextSpawnIdx - 1);
        int climbed = target - curIdx;
        var ta = GetAnchor(target);
        if (ta == null) { ta = SpawnAnchor(target); }

        // scripted parabolic flight from here to the target hook's hang point
        flyFromX = px; flyFromY = py;
        flyToX = ta.ax; flyToY = ta.ay - ROPE;
        float dist = Mathf.Abs(flyToY - flyFromY) + Mathf.Abs(flyToX - flyFromX);
        flyDur = Mathf.Clamp(dist * 0.042f, 0.28f, 0.5f);
        flyArc = 0.55f + climbed * 0.32f;
        flyTarget = target; flyT = 0f;
        state = State.Fly;

        // launch pop off the hook
        Juice.Pop(new Vector3(px, py, 0f), perfect ? new Color(1f, 0.92f, 0.5f) : new Color(0.6f, 0.85f, 1f), perfect ? 9 : 5);
        Juice.Shake(perfect ? 0.09f : 0.05f);

        int mult = surge ? 2 : 1;
        if (perfect)
        {
            perfects++; comboC++;
            if (comboC > longestChain) longestChain = comboC;
            bonusScore += mult * (12 + comboC * 3);

            int[] pent = { 0, 2, 4, 7, 9, 12, 14, 16, 19, 21, 24, 26, 28 };
            float semis = pent[Mathf.Min(comboC - 1, pent.Length - 1)];
            Juice.Blip(523.25f * Mathf.Pow(2f, semis / 12f), 0.09f, 0.4f);
            Juice.Blip(1046f, 0.05f, 0.22f);
            surgeFlash = Mathf.Max(surgeFlash, 0.7f);
            if (!surge && comboC >= SURGE_NEED) IgniteSurge();
        }
        else if (lastGrade == "GOOD")
        {
            Juice.Blip(392f, 0.07f, 0.3f);   // neutral: keeps chain, no increment
        }
        else
        {
            slips++; comboC = 0;
            if (surge) { surge = false; banner.text = ""; }
            Juice.Blip(180f, 0.09f, 0.32f);
        }

        if (climbed >= 2)
        {
            skips++;
            bonusScore += mult * climbed * 8;
        }
        if (surge) SpawnGhost();
    }

    void Attach()
    {
        curIdx = flyTarget;
        var an = GetAnchor(curIdx);
        if (an == null) { Die(); return; }
        px = an.ax; py = an.ay - ROPE;

        // start swinging toward the next hook's side, from straight-down (no snap)
        var next = GetAnchor(curIdx + 1);
        float nextX = next != null ? next.ax : AnchorX(curIdx + 1);
        swingDir = (nextX >= an.ax) ? 1 : -1;
        a = 0f; aVel = SWING_W0 * swingDir;
        state = State.Swing;

        Juice.Blip(swingDir < 0 ? 340f : 400f, 0.05f, 0.22f);
    }

    void IgniteSurge()
    {
        surge = true;
        banner.text = "SURGE  x2"; banner.color = new Color(1f, 0.8f, 0.3f); bannerTimer = 1.2f;
        Juice.Blip(660f, 0.14f, 0.4f); Juice.Blip(990f, 0.12f, 0.3f);
        Juice.Shake(0.22f); surgeFlash = 1.3f;
    }

    // ================================================================ orbs
    void SpawnOrbsAhead()
    {
        while (nextOrbIdx < curIdx + AHEAD)
        {
            if (nextOrbIdx % 3 == 0)   // sparse: a bonus orb midway between two hooks
            {
                float ay = AnchorY(nextOrbIdx) + DY * 0.5f;
                float ax = (AnchorX(nextOrbIdx) + AnchorX(nextOrbIdx + 1)) * 0.5f;
                var o = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(o); o.name = "Orb";
                o.transform.localScale = Vector3.one * 0.42f;
                var mat = MatUnlit(new Color(0.4f, 1f, 0.8f));
                o.GetComponent<Renderer>().sharedMaterial = mat;
                o.transform.position = new Vector3(ax, ay, 0f);
                orbs.Add(new Orb { tr = o.transform, mat = mat, y = ay, x = ax, live = true });
            }
            nextOrbIdx++;
        }
    }

    void UpdateOrbs()
    {
        for (int i = orbs.Count - 1; i >= 0; i--)
        {
            var o = orbs[i];
            if (!o.live) { if (o.y < camY - 26f) { Destroy(o.tr.gameObject); orbs.RemoveAt(i); } continue; }
            o.tr.Rotate(0f, 120f * Time.deltaTime, 0f, Space.Self);
            float dx = px - o.x, dy = py - o.y;
            if (dx * dx + dy * dy < 0.85f * 0.85f)
            {
                o.live = false; o.tr.gameObject.SetActive(false);
                orbGrab++;
                bonusScore += (surge ? 2 : 1) * 25;
                Juice.Blip(880f, 0.06f, 0.35f); Juice.Blip(1320f, 0.05f, 0.22f);
                Juice.Pop(new Vector3(o.x, o.y, 0f), new Color(0.5f, 1f, 0.85f), 7);
            }
            if (o.y < camY - 26f) { Destroy(o.tr.gameObject); orbs.RemoveAt(i); }
        }
    }

    // ================================================================ death / over
    void Die()
    {
        state = State.Over;
        surge = false;
        if (score > best) { best = score; PlayerPrefs.SetInt("grapplerise_best", best); PlayerPrefs.Save(); }
        Juice.Lose(); Juice.Shake(0.55f);
        Juice.Pop(new Vector3(px, py, 0f), new Color(0.35f, 0.85f, 1f), 22);
        hint.text = "";
        hudScore.gameObject.SetActive(false); hudBest.gameObject.SetActive(false);
        bool portrait = camComp != null && camComp.aspect < 0.95f;
        string tail = portrait ? "\n\nTAP to climb again" : "\n\nTAP / R  to climb again";
        banner.text = "ENGULFED!\nSCORE  " + score + "\nBEST  " + best + tail;
        banner.color = Color.white; bannerTimer = 999f;
        overTimer = 2.6f;
    }

    void UpdateOver()
    {
        if (Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Space) || (ptrDown && !ptrWasDown))
            ResetRun(false);
        else if (attract) { overTimer -= Time.deltaTime; if (overTimer <= 0f) ResetRun(true); }
        tapQueued = false;
    }

    // ================================================================ idle-demo autopilot
    // Release dead-centre of the GOLD window every up-swing. Never stalls (a window recurs every
    // pendulum period). If the tide is closing, release the instant we're rising regardless of grade.
    bool AttractWantsRelease()
    {
        if (state != State.Swing) return false;
        attractCd -= Time.deltaTime;
        if (attractCd > 0f) return false;

        bool up = aVel * swingDir > 0f;
        float aa = a * swingDir;
        bool tideClose = (py - tideY) < 8.5f;

        if (up && aa >= (WIN_LO + 0.06f) && aa <= (WIN_HI - 0.03f)) { attractCd = 0.05f; return true; }
        if (tideClose && up && aa > 0.2f) { attractCd = 0.05f; return true; }   // emergency
        return false;
    }

    // ================================================================ trail
    void SpawnGhost()
    {
        if (ghosts.Count > 12) return;
        var q = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(q); q.name = "Ghost";
        q.transform.position = new Vector3(px, py, 0f);
        q.transform.localScale = Vector3.one * 0.72f;
        var mat = MatUnlit(new Color(1f, 0.82f, 0.35f, 0.5f));
        q.GetComponent<Renderer>().sharedMaterial = mat;
        ghosts.Add(new Ghost { tr = q.transform, mat = mat, life = 0.4f });
    }

    void UpdateGhosts(float dt)
    {
        for (int i = ghosts.Count - 1; i >= 0; i--)
        {
            var g = ghosts[i];
            g.life -= dt;
            var c = g.mat.color; c.a = Mathf.Clamp01(g.life / 0.4f) * 0.5f; g.mat.color = c;
            g.tr.localScale *= 1f + dt * 0.6f;
            if (g.life <= 0f) { Destroy(g.tr.gameObject); ghosts.RemoveAt(i); }
        }
    }

    // ================================================================ grappler transform / fx
    void UpdateGrapplerTransform(float dt)
    {
        grappler.position = new Vector3(px, py, 0f);

        // lean into the swing / dive during flight
        float lean = (state == State.Swing) ? -a * swingDir * 26f : (flyToX - flyFromX > 0 ? -18f : 18f);
        float spin = surge ? Mathf.Sin(Time.time * 20f) * 6f : 0f;
        Quaternion want = Quaternion.Euler(0f, spin, lean);
        body.localRotation = dt > 0f ? Quaternion.Slerp(body.localRotation, want, 1f - Mathf.Exp(-dt * 14f)) : want;

        // tether: connect grappler to the current hook while swinging (hidden mid-flight)
        var an = GetAnchor(curIdx);
        bool showRope = state == State.Swing && an != null;
        tether.gameObject.SetActive(showRope);
        if (showRope)
        {
            Vector3 aPos = new Vector3(an.ax, an.ay, 0f);
            Vector3 mid = (aPos + grappler.position) * 0.5f;
            Vector3 dir = aPos - grappler.position;
            float len = dir.magnitude;
            tether.position = mid;
            tether.up = dir.sqrMagnitude > 1e-4f ? dir.normalized : Vector3.up;
            tether.localScale = new Vector3(0.07f, len * 0.5f, 0.07f);
        }

        // CORE = the release-window readout
        bool up = aVel * swingDir > 0f;
        float aa = a * swingDir;
        Color coreCol;
        if (state != State.Swing) coreCol = new Color(0.5f, 0.85f, 1f);
        else if (up && aa >= WIN_LO && aa <= WIN_HI) coreCol = new Color(1f, 0.85f, 0.3f);   // GO
        else if (up && aa > WIN_HI) coreCol = new Color(1f, 0.5f, 0.3f);                      // late
        else coreCol = new Color(0.28f, 0.55f, 0.95f);                                        // not yet
        coreMat.color = Color.Lerp(coreMat.color, coreCol, 1f - Mathf.Exp(-dt * 18f));
        float pulse = (state == State.Swing && up && aa >= WIN_LO && aa <= WIN_HI)
                      ? 1.12f + Mathf.Sin(Time.time * 24f) * 0.14f : 1f;
        core.localScale = Vector3.one * 0.5f * pulse;
        tetherMat.color = coreMat.color;
    }

    // ================================================================ camera
    float CamDist()
    {
        float aspect = Mathf.Max(0.35f, camComp != null ? camComp.aspect : 1.6f);
        return 11.5f + Mathf.Clamp((1.25f - aspect), 0f, 0.95f) * 7f;
    }

    void UpdateCamera(float dt)
    {
        if (camComp == null) return;
        AdjustHud();

        float wantY = py + 1.9f;
        camY = Mathf.SmoothDamp(camY, wantY, ref camVel2, 0.17f);

        float targetFov = FOV + (surge ? 6f : 0f);
        camComp.fieldOfView = Mathf.Lerp(camComp.fieldOfView, targetFov, dt * 3f);

        Vector3 want = new Vector3(0f, camY, -CamDist());
        cam.position = Vector3.SmoothDamp(cam.position, want, ref camVel, 0.12f);
        Quaternion look = Quaternion.LookRotation(new Vector3(0f, camY + 1.6f, 0f) - cam.position, Vector3.up);
        cam.rotation = look;
        if (shakeT > 0.001f)
        {
            shakeT = Mathf.Lerp(shakeT, 0f, dt * 9f);
            cam.rotation = look * Quaternion.Euler(Random.insideUnitSphere * shakeT * 2f);
        }

        // keep spires & tide filling the view around the camera
        if (spireL) spireL.position = new Vector3(0f, camY, 0f);
        if (spireR) spireR.position = new Vector3(0f, camY, 0f);
        if (tideRoot) tideRoot.position = new Vector3(0f, tideY, 0f);
    }

    void UpdateFx(float dt)
    {
        if (surgeFlash > 0f) surgeFlash = Mathf.Max(0f, surgeFlash - dt * 2f);

        // rotate hook rings + pulse the current hook
        for (int i = 0; i < anchors.Count; i++)
        {
            var an = anchors[i];
            if (an.ring) an.ring.Rotate(0f, 0f, 40f * dt, Space.Self);
            float b = (an.idx == curIdx) ? 1f + Mathf.Sin(Time.time * 8f) * 0.25f : 0.7f;
            an.glow.color = new Color(1f, 0.85f * b, 0.35f * b, 1f);
        }

        // surge golden bloom
        float sA = (surge && state != State.Over) ? 0.07f + Mathf.Sin(Time.time * 9f) * 0.02f : 0f;
        var sr = surgeTint.GetComponent<Renderer>();
        SetAlpha(surgeTint, Mathf.MoveTowards(sr.sharedMaterial.color.a, sA, dt * 1.4f));

        // danger vignette as the tide closes
        float gap = py - tideY;
        float dA = (state != State.Over && gap < DANGER_GAP) ? Mathf.Clamp01(1f - gap / DANGER_GAP) * 0.32f : 0f;
        var dr = dangerTint.GetComponent<Renderer>();
        SetAlpha(dangerTint, Mathf.MoveTowards(dr.sharedMaterial.color.a, dA, dt * 2.5f));
        if (state != State.Over && gap < DANGER_GAP * 0.5f) Juice.Shake(0.05f);

        // tide crest flicker
        if (tideTopMat != null) tideTopMat.color = new Color(0.2f, 0.7f + Mathf.Sin(Time.time * 12f) * 0.12f, 1f);

        // combo readout
        if (comboC >= 2 && state != State.Over)
        {
            bool portrait = camComp != null && camComp.aspect < 0.95f;
            comboText.text = (surge ? "SURGE x2  ·  " : "") + "CHAIN x" + comboC;
            comboText.color = surge ? new Color(1f, 0.82f, 0.32f) : new Color(0.75f, 1f, 0.95f);
            comboText.characterSize = ((portrait ? 0.05f : 0.078f) + surgeFlash * 0.026f) * hudScale;
        }
        else comboText.text = "";

        if (bannerTimer > 0f && state != State.Over)
        {
            bannerTimer -= dt;
            if (bannerTimer <= 0f) banner.text = "";
        }

        if (showDbg)
            dbg.text = string.Format(
                "fps {0:00}  state {1}  attract {2}\nidx {3}  swingDir {4}  a {5:0.000}  aVel {6:0.00}  grade {7}\npx {8:0.0}  py {9:0.0}  maxY {10:0.0}  tideY {11:0.0}  gap {12:0.0}  tSpd {13:0.0}\nchain {14} (max {15})  surge {16}  P {17}  slip {18}  skip {19}  orbs {20}\nscore {21}  anchors {22}  orbs# {23}",
                fps, state, attract, curIdx, swingDir, a, aVel, lastGrade,
                px, py, maxY, tideY, py - tideY, tideSpeed,
                comboC, longestChain, surge, perfects, slips, skips, orbGrab,
                score, anchors.Count, orbs.Count);
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE  " + score + "\nHEIGHT  " + Mathf.RoundToInt(Mathf.Max(0f, maxY)) + " m";
        if (hudBest) hudBest.text = "BEST\n" + best;
    }

    void SetAlpha(Transform t, float alpha)
    {
        var r = t.GetComponent<Renderer>();
        if (r == null) return;
        var c = r.sharedMaterial.color; c.a = alpha; r.sharedMaterial.color = c;
    }
}
