using System.Collections.Generic;
using BoneLib;
using HarmonyLib;
using Il2CppSLZ.Marrow;
using Il2CppSLZ.Marrow.AI;
using Il2CppSLZ.Marrow.PuppetMasta;
using MelonLoader;
using UnityEngine;
using Page = BoneLib.BoneMenu.Page;
using Random = UnityEngine.Random;
using Object = UnityEngine.Object;

namespace ScrubStuff
{
    [HarmonyPatch(typeof(Gun), nameof(Gun.OnFire))]
    static class Blood
    {
        // Lower these if your Quest lags
        const int MaxMarks = 600, MaxDrops = 300, MaxRunners = 45, MaxWounds = 10;

        class Drop { public GameObject Obj; public Vector3 Velocity; public float Life, Width; }
        class Runner { public Vector3 Pos, Normal, Last; public float Life, Speed, Width; }
        class Wound { public Transform Body; public Vector3 Pos, Dir; public float Age, Next; }
        class Pool { public GameObject Obj; public float Size; }
        class Stumble { public AIBrain Brain; public PuppetMaster Puppet; public float Pin, Muscle, Time; }

        static readonly List<Stumble> stumbles = new List<Stumble>();
        static bool stumbling = true;
        static float gore = 1f, shove = 1f;

        static readonly Queue<GameObject> marks = new Queue<GameObject>();
        static readonly List<Drop> drops = new List<Drop>();
        static readonly List<Runner> runners = new List<Runner>();
        static readonly List<Wound> wounds = new List<Wound>();
        static readonly List<Pool> pools = new List<Pool>();

        static bool started, menuMade, enabled = true;
        static Material fresh, dark, pale, paler;
        static Mesh[] blobs;
        static Mesh hand, foot, ball;

        static readonly int[] handBlood = new int[2];
        static readonly Vector3[] handLast = new Vector3[2];
        static int footBlood, footSide = 1;
        static Vector3 footLast;

        static bool Prepare()
        {
            if (!started)
            {
                started = true;
                MelonEvents.OnUpdate.Subscribe(Update);
                // dead NPCs stay limp
                Hooking.OnNPCBrainDie += brain => stumbles.RemoveAll(x => x.Brain == brain);
            }
            return true;
        }

        // ---------- shooting ----------
        static void Postfix(Gun __instance)
        {
            if (__instance == null || __instance.firePointTransform == null) return;
            Transform muzzle = __instance.firePointTransform;
            if (!Physics.Raycast(muzzle.position, muzzle.forward, out RaycastHit hit, 100f, ~0, QueryTriggerInteraction.Ignore)) return;
            AIBrain brain = hit.collider.GetComponentInParent<AIBrain>();
            if (brain == null) return;
            if (stumbling) Stagger(brain, hit, muzzle.forward);
            if (!enabled) return;
            Setup();

            Vector3 shot = muzzle.forward;
            Transform body = hit.collider.transform;
            Vector3 exit = hit.point;
            if (hit.collider.Raycast(new Ray(hit.point + shot * 0.6f, -shot), out RaycastHit back, 0.6f)) exit = back.point;

            // blood comes out of both sides
            Bleed(body, hit.point, hit.normal);
            Bleed(body, exit, shot);
            bool head = hit.collider.name.ToLower().Contains("head") || body.name.ToLower().Contains("head");
            float amount = gore * (head ? 2f : 1f);
            Spray(exit, shot, (int)(60 * amount), 6.5f, 0.45f);
            Spray(hit.point, hit.normal, (int)(30 * amount), 3.5f, 0.7f);
            Spray(exit, Vector3.up, (int)(15 * amount), 3f, 0.8f);

            // big splash on whatever is behind them
            if (Surface(exit, shot, 4f, out RaycastHit wall))
                for (int i = 0; i < (head ? 9 : 5); i++)
                {
                    Vector3 offset = Vector3.ProjectOnPlane(Random.insideUnitSphere * 0.3f, wall.normal);
                    if (Surface(wall.point + wall.normal * 0.1f + offset, -wall.normal, 0.2f, out RaycastHit spot))
                        Land(spot, Vector3.down, Random.Range(0.02f, i == 0 ? 0.08f : 0.045f));
                }
        }

        static void Bleed(Transform body, Vector3 point, Vector3 dir)
        {
            Mark(Blob(), fresh, point, dir, Random.insideUnitSphere, Random.Range(0.022f, 0.035f), body);
            wounds.Add(new Wound { Body = body, Pos = body.InverseTransformPoint(point), Dir = body.InverseTransformDirection(dir) });
            if (wounds.Count > MaxWounds) wounds.RemoveAt(0);
        }

        static void Spray(Vector3 point, Vector3 dir, int count, float speed, float spread)
        {
            for (int i = 0; i < count; i++)
            {
                Vector3 v = (dir + Random.insideUnitSphere * spread).normalized * Random.Range(speed * 0.3f, speed);
                AddDrop(point + dir * 0.02f, v, Random.Range(0.004f, 0.015f));
            }
        }

        static void AddDrop(Vector3 pos, Vector3 velocity, float width)
        {
            if (drops.Count >= MaxDrops) return;
            var obj = Make(ball, fresh);
            obj.transform.position = pos;
            obj.transform.localScale = Vector3.one * width;
            drops.Add(new Drop { Obj = obj, Velocity = velocity, Life = 3f, Width = width });
        }

        // ---------- stumbling ----------
        // knock the body part back and loosen the ragdoll so they have to recover
        static void Stagger(AIBrain brain, RaycastHit hit, Vector3 shot)
        {
            if (hit.rigidbody != null)
                hit.rigidbody.AddForceAtPosition((shot + Random.insideUnitSphere * 0.3f) * (12f * shove), hit.point, ForceMode.Impulse);

            PuppetMaster puppet = brain.GetComponentInChildren<PuppetMaster>();
            if (puppet == null) return;
            Stumble s = stumbles.Find(x => x.Puppet == puppet);
            if (s == null)
            {
                s = new Stumble { Brain = brain, Puppet = puppet, Pin = puppet.pinWeight, Muscle = puppet.muscleWeight };
                stumbles.Add(s);
            }
            s.Time = 0f;
        }

        static void UpdateStumbles(float dt)
        {
            for (int i = stumbles.Count - 1; i >= 0; i--)
            {
                Stumble s = stumbles[i];
                if (s.Puppet == null) { stumbles.RemoveAt(i); continue; }
                s.Time += dt;
                float k = Mathf.Clamp01((s.Time - 0.35f) / 1.4f);   // loose, then slowly regain balance
                s.Puppet.pinWeight = s.Pin * Mathf.Lerp(0.15f, 1f, k);
                s.Puppet.muscleWeight = s.Muscle * Mathf.Lerp(0.55f, 1f, k);
                if (k >= 1f) stumbles.RemoveAt(i);
            }
        }

        // ---------- every frame ----------
        static void Update()
        {
            if (!menuMade && Player.RigManager != null)
            {
                menuMade = true;
                Page page = Page.Root.CreatePage("Scrub Stuff", Color.green);
                page.CreateBool("Blood Effects", Color.red, enabled, v => enabled = v);
                page.CreateFunction("Clean Up Blood", Color.white, Clean);
                page.CreateFloat("Gore Amount", Color.red, gore, 0.25f, 0.25f, 2f, v => gore = v);
                page.CreateBool("NPC Stumble", Color.cyan, stumbling, v => stumbling = v);
                page.CreateFloat("Stumble Force", Color.cyan, shove, 0.25f, 0.25f, 3f, v => shove = v);
            }
            float dt = Time.deltaTime;
            UpdateStumbles(dt);
            if (!enabled || blobs == null) return;

            UpdateWounds(dt);
            UpdateDrops(dt);
            UpdateRunners(dt);
            if (Player.Head != null && Player.HandsExist)
            {
                Hands(0, Player.LeftHand.transform);
                Hands(1, Player.RightHand.transform);
                Feet();
            }
        }

        // pumps in time with a heartbeat and gets weaker
        static void UpdateWounds(float dt)
        {
            for (int i = wounds.Count - 1; i >= 0; i--)
            {
                Wound w = wounds[i];
                w.Age += dt;
                if (w.Body == null || !w.Body.gameObject.activeInHierarchy || w.Age > 12f) { wounds.RemoveAt(i); continue; }
                w.Next -= dt;
                if (w.Next > 0f || w.Age % 0.65f > 0.3f) continue;
                w.Next = 0.025f;
                float power = 1f - w.Age / 12f;
                float wave = Mathf.Sin(w.Age % 0.65f / 0.3f * Mathf.PI);
                Vector3 v = w.Body.TransformDirection(w.Dir) * ((1f + 3.5f * wave) * power * gore) + Vector3.up * (0.6f * wave) + Random.insideUnitSphere * 0.2f;
                for (int j = 0; j < 2; j++)
                    AddDrop(w.Body.TransformPoint(w.Pos), v * Random.Range(0.85f, 1.1f), Random.Range(0.006f, 0.014f));
            }
        }

        static void UpdateDrops(float dt)
        {
            for (int i = drops.Count - 1; i >= 0; i--)
            {
                Drop d = drops[i];
                d.Life -= dt;
                if (d.Obj == null || d.Life <= 0f) { if (d.Obj != null) Object.Destroy(d.Obj); drops.RemoveAt(i); continue; }

                d.Velocity += Physics.gravity * dt;
                Vector3 pos = d.Obj.transform.position;
                Vector3 step = d.Velocity * dt;
                if (Physics.Raycast(pos, step.normalized, out RaycastHit hit, step.magnitude, ~0, QueryTriggerInteraction.Ignore) && hit.rigidbody == null)
                {
                    Land(hit, d.Velocity, d.Width);
                    Object.Destroy(d.Obj);
                    drops.RemoveAt(i);
                    continue;
                }
                // stretched along the direction of travel
                d.Obj.transform.position = pos + step;
                if (d.Velocity.sqrMagnitude > 0.01f) d.Obj.transform.rotation = Quaternion.LookRotation(d.Velocity);
                d.Obj.transform.localScale = new Vector3(d.Width, d.Width, d.Width * (1f + d.Velocity.magnitude * 2.5f));
            }
        }

        static void Land(RaycastHit hit, Vector3 velocity, float width)
        {
            Vector3 n = hit.normal;
            if (n.y > 0.95f) { AddToPool(hit.point, n, width); return; }

            Vector3 along = Vector3.ProjectOnPlane(velocity, n);
            var obj = Mark(Blob(), fresh, hit.point, n, along, width * Random.Range(1.5f, 3.5f), null);
            Vector3 s = obj.transform.localScale;
            obj.transform.localScale = new Vector3(s.x * 0.7f, s.y * Random.Range(1f, 2.2f), s.z);

            // some hits on walls and slopes start to run
            if (runners.Count < MaxRunners && Random.value < 0.25f)
                runners.Add(new Runner { Pos = hit.point, Last = hit.point, Normal = n, Life = Random.Range(1.5f, 5f), Speed = Random.Range(0.04f, 0.2f), Width = width * Random.Range(0.8f, 1.5f) });
        }

        static void AddToPool(Vector3 point, Vector3 normal, float width)
        {
            pools.RemoveAll(p => p.Obj == null);
            foreach (Pool p in pools)
            {
                Vector3 off = p.Obj.transform.position - point;
                if (Mathf.Abs(off.y) < 0.05f && off.magnitude < p.Size + 0.06f)
                {
                    p.Size = Mathf.Min(p.Size + width * 0.45f * gore, 0.75f);
                    p.Obj.transform.localScale = Vector3.one * p.Size;
                    if (p.Size > 0.12f) p.Obj.GetComponent<MeshRenderer>().sharedMaterial = dark;
                    return;
                }
            }
            float size = width * 2.5f;
            pools.Add(new Pool { Obj = Mark(Blob(), fresh, point, normal, Random.insideUnitSphere, size, null), Size = size });
        }

        // creeps downhill, and falls off when it reaches an edge
        static void UpdateRunners(float dt)
        {
            for (int i = runners.Count - 1; i >= 0; i--)
            {
                Runner r = runners[i];
                r.Life -= dt;
                Vector3 down = Vector3.ProjectOnPlane(Vector3.down, r.Normal);
                if (r.Life <= 0f || down.sqrMagnitude < 0.01f) { runners.RemoveAt(i); continue; }

                Vector3 next = r.Pos + down.normalized * (r.Speed * dt);
                if (!Physics.Raycast(next + r.Normal * 0.03f, -r.Normal, out RaycastHit hit, 0.07f, ~0, QueryTriggerInteraction.Ignore))
                {
                    AddDrop(r.Pos + r.Normal * 0.01f, down.normalized * 0.2f, r.Width);
                    runners.RemoveAt(i);
                    continue;
                }
                r.Pos = hit.point;
                r.Normal = hit.normal;
                if (Vector3.Distance(r.Pos, r.Last) > r.Width * 1.2f)
                {
                    var obj = Mark(Blob(), fresh, r.Pos, r.Normal, down, r.Width, null);
                    obj.transform.localScale = new Vector3(r.Width * 0.7f, r.Width * 1.8f, r.Width);
                    r.Last = r.Pos;
                }
            }
        }

        // ---------- handprints and footprints ----------
        static bool Surface(Vector3 from, Vector3 dir, float dist, out RaycastHit best)
        {
            best = default;
            bool found = false;
            foreach (RaycastHit h in Physics.RaycastAll(from, dir, dist, ~0, QueryTriggerInteraction.Ignore))
            {
                if (h.rigidbody != null) continue;
                if (!found || h.distance < best.distance) { best = h; found = true; }
            }
            return found;
        }

        static bool InPool(Vector3 point, float reach)
        {
            foreach (Pool p in pools)
                if (p.Obj != null && Vector3.Distance(p.Obj.transform.position, point) < p.Size * 0.8f + reach) return true;
            return false;
        }

        static void Hands(int i, Transform t)
        {
            if (InPool(t.position, 0.08f)) { handBlood[i] = 4; handLast[i] = t.position; return; }
            if (handBlood[i] <= 0 || Vector3.Distance(t.position, handLast[i]) < 0.18f) return;

            foreach (Vector3 dir in new[] { t.forward, -t.forward, t.right, -t.right, t.up, -t.up })
            {
                if (!Surface(t.position, dir, 0.09f, out RaycastHit hit)) continue;
                Mark(hand, handBlood[i] > 2 ? fresh : pale, hit.point, hit.normal, Vector3.ProjectOnPlane(t.forward, hit.normal), 0.09f, null);
                handBlood[i]--;
                handLast[i] = t.position;
                return;
            }
        }

        static void Feet()
        {
            if (!Surface(Player.Head.position, Vector3.down, 2.3f, out RaycastHit floor)) return;
            if (InPool(floor.point, 0.1f)) { footBlood = 9; footLast = floor.point; return; }
            if (footBlood <= 0) return;

            Vector3 move = Vector3.ProjectOnPlane(floor.point - footLast, Vector3.up);
            if (move.magnitude < 0.4f) return;
            footSide = -footSide;
            Vector3 side = Vector3.Cross(Vector3.up, move.normalized) * (0.1f * footSide);
            Material shade = footBlood > 6 ? fresh : footBlood > 3 ? pale : paler;
            Mark(foot, shade, floor.point + side, floor.normal, move, 0.13f, null);
            footBlood--;
            footLast = floor.point;
        }

        // ---------- shapes and colours ----------
        static void Setup()
        {
            if (blobs != null && fresh != null && blobs[0] != null) return;
            fresh = Paint(new Color(0.25f, 0.004f, 0.004f), 0.75f);
            dark = Paint(new Color(0.11f, 0f, 0f), 0.85f);
            pale = Paint(new Color(0.32f, 0.04f, 0.04f), 0.4f);
            paler = Paint(new Color(0.42f, 0.17f, 0.16f), 0.2f);

            blobs = new Mesh[8];
            for (int i = 0; i < blobs.Length; i++)
            {
                var v = new List<Vector3>(); var t = new List<int>();
                Ellipse(v, t, 0f, 0f, 1f, 1f, 0.22f);
                for (int j = 0; j < 5; j++)   // little specks around the edge
                {
                    Vector2 p = Random.insideUnitCircle.normalized * Random.Range(1.2f, 1.9f);
                    Ellipse(v, t, p.x, p.y, 0.12f, 0.12f, 0.3f);
                }
                blobs[i] = Build(v, t);
            }

            var hv = new List<Vector3>(); var ht = new List<int>();
            Ellipse(hv, ht, 0f, -0.25f, 0.42f, 0.5f, 0.08f);
            for (int f = 0; f < 4; f++) Ellipse(hv, ht, -0.3f + f * 0.2f, 0.6f, 0.085f, 0.42f, 0.05f);
            Ellipse(hv, ht, 0.58f, -0.05f, 0.14f, 0.32f, 0.05f);
            hand = Build(hv, ht);

            var fv = new List<Vector3>(); var ft = new List<int>();
            Ellipse(fv, ft, 0f, 0.35f, 0.4f, 0.6f, 0.05f);
            Ellipse(fv, ft, 0f, -0.65f, 0.3f, 0.3f, 0.05f);
            foot = Build(fv, ft);

            var temp = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            ball = temp.GetComponent<MeshFilter>().sharedMesh;
            Object.Destroy(temp);
        }

        static Material Paint(Color color, float shine)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Lit (PBR Workflow)");
            var m = new Material(shader);
            m.color = color;
            m.SetColor("_BaseColor", color);
            m.SetFloat("_Smoothness", shine);
            m.enableInstancing = true;
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        static void Ellipse(List<Vector3> v, List<int> t, float x, float y, float rx, float ry, float rough)
        {
            const int n = 20;
            int center = v.Count;
            v.Add(new Vector3(x, y, 0f));
            for (int i = 0; i < n; i++)
            {
                float a = i * Mathf.PI * 2f / n;
                float r = 1f + Random.Range(-rough, rough);
                v.Add(new Vector3(x + Mathf.Cos(a) * rx * r, y + Mathf.Sin(a) * ry * r, 0f));
                t.Add(center); t.Add(center + 1 + i); t.Add(center + 1 + (i + 1) % n);
            }
        }

        static Mesh Build(List<Vector3> v, List<int> t)
        {
            var normals = new Vector3[v.Count];
            for (int i = 0; i < normals.Length; i++) normals[i] = Vector3.forward;
            var m = new Mesh();
            m.vertices = v.ToArray();
            m.normals = normals;
            m.triangles = t.ToArray();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        static Mesh Blob() => blobs[Random.Range(0, blobs.Length)];

        static GameObject Make(Mesh mesh, Material material)
        {
            var obj = new GameObject("ScrubBlood");
            obj.AddComponent<MeshFilter>().sharedMesh = mesh;
            obj.AddComponent<MeshRenderer>().sharedMaterial = material;
            return obj;
        }

        static GameObject Mark(Mesh mesh, Material material, Vector3 point, Vector3 normal, Vector3 up, float size, Transform parent)
        {
            var obj = Make(mesh, material);
            obj.transform.position = point + normal * Random.Range(0.002f, 0.006f);
            obj.transform.rotation = Quaternion.LookRotation(normal, up);
            obj.transform.localScale = Vector3.one * size;
            if (parent != null) obj.transform.SetParent(parent, true);

            marks.Enqueue(obj);
            while (marks.Count > MaxMarks)
            {
                GameObject old = marks.Dequeue();
                if (old != null) Object.Destroy(old);
            }
            return obj;
        }

        static void Clean()
        {
            while (marks.Count > 0) { var o = marks.Dequeue(); if (o != null) Object.Destroy(o); }
            foreach (Drop d in drops) if (d.Obj != null) Object.Destroy(d.Obj);
            drops.Clear(); runners.Clear(); wounds.Clear(); pools.Clear();
            handBlood[0] = handBlood[1] = footBlood = 0;
        }
    }
}
