using System.Collections.Generic;
using BoneLib;
using BoneLib.BoneMenu;
using HarmonyLib;
using Il2CppSLZ.Marrow;
using Il2CppSLZ.Marrow.AI;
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
        const int MaxSplats = 200;   // lower this if your Quest lags
        static bool started, menuMade, enabled = true;
        static Material material;
        static readonly Queue<GameObject> splats = new Queue<GameObject>();
        static readonly List<Drop> drops = new List<Drop>();

        class Drop { public GameObject Obj; public Vector3 Velocity; public float Life; }

        // Harmony calls this when the mod loads
        static bool Prepare()
        {
            if (!started) { started = true; MelonEvents.OnUpdate.Subscribe(Update); }
            return true;
        }

        static void Postfix(Gun __instance)
        {
            if (!enabled || __instance == null || __instance.firePointTransform == null) return;
            Transform muzzle = __instance.firePointTransform;
            if (!Physics.Raycast(muzzle.position, muzzle.forward, out RaycastHit hit, 100f, ~0, QueryTriggerInteraction.Ignore)) return;
            if (hit.collider.GetComponentInParent<AIBrain>() == null) return;

            // wound and smaller marks on the body
            Splat(hit.point, hit.normal, Random.Range(0.03f, 0.05f), hit.collider.transform);
            for (int i = 0; i < 3; i++)
            {
                Vector3 from = hit.point + hit.normal * 0.15f + Random.insideUnitSphere * 0.08f;
                if (hit.collider.Raycast(new Ray(from, -hit.normal), out RaycastHit body, 0.4f))
                    Splat(body.point, body.normal, Random.Range(0.01f, 0.025f), hit.collider.transform);
            }

            // spray onto walls and floors behind and below
            for (int i = 0; i < 6; i++)
            {
                Vector3 dir = (muzzle.forward + Random.insideUnitSphere * 0.45f + Vector3.down * (i * 0.15f)).normalized;
                bool found = false;
                RaycastHit nearest = default;
                foreach (RaycastHit wall in Physics.RaycastAll(hit.point, dir, 4f, ~0, QueryTriggerInteraction.Ignore))
                {
                    if (wall.rigidbody != null) continue;   // skip bodies and loose objects
                    if (!found || wall.distance < nearest.distance) { nearest = wall; found = true; }
                }
                if (found) Splat(nearest.point, nearest.normal, Random.Range(0.04f, 0.16f), null);
            }

            // falling droplets
            for (int i = 0; i < 10; i++)
            {
                GameObject obj = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Object.Destroy(obj.GetComponent<Collider>());
                obj.transform.position = hit.point + hit.normal * 0.02f;
                obj.transform.localScale = Vector3.one * Random.Range(0.006f, 0.016f);
                obj.GetComponent<MeshRenderer>().sharedMaterial = GetMaterial();
                Vector3 side = i < 5 ? hit.normal : muzzle.forward;
                drops.Add(new Drop { Obj = obj, Velocity = side * Random.Range(0.4f, 2f) + Random.insideUnitSphere, Life = 3f });
            }
        }

        static Material GetMaterial()
        {
            if (material == null)
            {
                Shader shader = Shader.Find("Universal Render Pipeline/Lit");
                if (shader == null) shader = Shader.Find("Universal Render Pipeline/Lit (PBR Workflow)");
                material = new Material(shader);
                material.color = new Color(0.22f, 0f, 0f);
                material.SetColor("_BaseColor", new Color(0.22f, 0f, 0f));
                material.SetFloat("_Smoothness", 0.85f);   // wet shine
                material.hideFlags = HideFlags.DontUnloadUnusedAsset;
            }
            return material;
        }

        // A flat, ragged-edged blob stuck to a surface
        static void Splat(Vector3 point, Vector3 normal, float size, Transform parent)
        {
            const int n = 16;
            var verts = new Vector3[n + 1];
            var normals = new Vector3[n + 1];
            var tris = new int[n * 3];
            normals[0] = Vector3.forward;
            for (int i = 0; i < n; i++)
            {
                float a = i * Mathf.PI * 2f / n;
                float r = Random.Range(0.45f, 1f) * (Random.value < 0.15f ? 1.7f : 1f);
                verts[i + 1] = new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, 0f);
                normals[i + 1] = Vector3.forward;
                tris[i * 3] = 0;
                tris[i * 3 + 1] = i + 1;
                tris[i * 3 + 2] = (i + 1) % n + 1;
            }
            var mesh = new Mesh();
            mesh.vertices = verts;
            mesh.normals = normals;
            mesh.triangles = tris;

            var obj = new GameObject("ScrubBlood");
            obj.AddComponent<MeshFilter>().mesh = mesh;
            obj.AddComponent<MeshRenderer>().sharedMaterial = GetMaterial();
            obj.transform.position = point + normal * Random.Range(0.002f, 0.005f);
            obj.transform.rotation = Quaternion.LookRotation(normal);
            obj.transform.localScale = Vector3.one * size;
            if (parent != null) obj.transform.SetParent(parent, true);

            splats.Enqueue(obj);
            while (splats.Count > MaxSplats) Remove(splats.Dequeue());
        }

        static void Remove(GameObject obj)
        {
            if (obj == null) return;
            var filter = obj.GetComponent<MeshFilter>();
            if (filter != null) Object.Destroy(filter.sharedMesh);
            Object.Destroy(obj);
        }

        static void Update()
        {
            if (!menuMade && Player.RigManager != null)
            {
                menuMade = true;
                Page page = Page.Root.CreatePage("Scrub Stuff", Color.green);
                page.CreateBool("Blood Effects", Color.red, enabled, v => enabled = v);
                page.CreateFunction("Clean Up Blood", Color.white, () => { while (splats.Count > 0) Remove(splats.Dequeue()); });
            }

            float dt = Time.deltaTime;
            for (int i = drops.Count - 1; i >= 0; i--)
            {
                Drop d = drops[i];
                d.Life -= dt;
                if (d.Obj == null || d.Life <= 0f)
                {
                    if (d.Obj != null) Object.Destroy(d.Obj);
                    drops.RemoveAt(i);
                    continue;
                }
                d.Velocity += Physics.gravity * dt;
                Vector3 pos = d.Obj.transform.position;
                Vector3 step = d.Velocity * dt;
                if (Physics.Raycast(pos, step.normalized, out RaycastHit hit, step.magnitude, ~0, QueryTriggerInteraction.Ignore) && hit.rigidbody == null)
                {
                    Splat(hit.point, hit.normal, Random.Range(0.012f, 0.035f), null);
                    Object.Destroy(d.Obj);
                    drops.RemoveAt(i);
                    continue;
                }
                d.Obj.transform.position = pos + step;
            }
        }
    }
}
