// NK "Nuclear Kamikaze" - an unarmed Q-4D Hammerhead variant for Nuclear Option (BepInEx 5).
// Cloned at runtime from the stock drone; no game files are modified.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Mirage;
using NuclearOption.SavedMission;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace NuclearKamikaze
{
    [BepInPlugin("com.nuclearkamikaze.nuclearoption", "Nuclear Kamikaze", "1.2.0")]
    public class Plugin : BaseUnityPlugin
    {
        public const string Key = "NK_UCAV1";
        private const string DonorKey = "UCAV1";
        private const int PrefabHash = 1629384712;

        internal static Plugin Instance;
        internal static ManualLogSource Log;
        internal static AircraftDefinition Donor, Variant;

        internal static ConfigEntry<string> Yield;
        internal static ConfigEntry<int> Flares;
        internal static ConfigEntry<float> EcmBoost, LaserRange, LaserDwell, LaserRecharge, CrashSpeed, Price;
        internal static ConfigEntry<bool> Hunt;
        internal static ConfigEntry<float> HuntDelay, HuntRange, HuntAltitude, Fuse, FriendlyRadius;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            Yield = Config.Bind("Warhead", "Yield", "1.5kt",
                new ConfigDescription("Which GPO-N explosion to use.", new AcceptableValueList<string>("1.5kt", "250kt")));
            CrashSpeed = Config.Bind("Warhead", "CrashSpeed", 30f, "An impact faster than this (m/s) sets the warhead off.");
            Flares = Config.Bind("Defence", "Flares", 400, "Number of flares carried.");
            EcmBoost = Config.Bind("Defence", "EcmEndurance", 4f, "Capacitor size and recharge compared with a normal jammer.");
            LaserRange = Config.Bind("Laser", "RangeMeters", 1200f, "How close an incoming missile must be.");
            LaserDwell = Config.Bind("Laser", "BurnSeconds", 0.4f, "Time the beam must stay on a missile to kill it.");
            LaserRecharge = Config.Bind("Laser", "RechargeSeconds", 1.5f, "Pause after each kill. Salvos can still get through.");
            Price = Config.Bind("Airframe", "Price", -1f, "Cost in millions. -1 = same as the Hammerhead.");
            Hunt = Config.Bind("Hunting", "Enabled", true,
                "Unpiloted NKs fly at enemy vehicles, ships and buildings your side has spotted, and detonate.");
            HuntDelay = Config.Bind("Hunting", "DelaySeconds", 4f, "Wait after launch before hunting, to get clear of the carrier.");
            HuntRange = Config.Bind("Hunting", "RangeMeters", 60000f, "How far away a target may be.");
            HuntAltitude = Config.Bind("Hunting", "CruiseAltitude", 200f, "Height above ground on the way to a target.");
            Fuse = Config.Bind("Hunting", "FuseMeters", 60f, "Detonate this close to the target.");
            FriendlyRadius = Config.Bind("Hunting", "FriendlySafeMeters", -1f,
                "Never choose a target or trigger the fuse with a friendly this close. -1 = 600 (1.5kt) or 3500 (250kt), 0 = off.");

            Harmony harmony = new Harmony("com.nuclearkamikaze.nuclearoption");
            Patch(harmony, AccessTools.Method(typeof(Encyclopedia), "AfterLoad", Type.EmptyTypes), null, "AfterLoad");
            Patch(harmony, AccessTools.Method(typeof(Hangar), "GetAvailableAircraft"), null, "OfferInHangar");
            Patch(harmony, AccessTools.Method(typeof(Hangar), "CanSpawnAircraft"), null, "AllowInHangar");
            Patch(harmony, AccessTools.Method(typeof(Aircraft), "ReturnToInventory"), "Returned", null);
            Patch(harmony, AccessTools.Method(typeof(Aircraft), "UnitDisabled"), "Disabled", null);
            SceneManager.sceneLoaded += OnSceneLoaded;
            Logger.LogInfo("Nuclear Kamikaze 1.2.0 loaded.");
        }

        private void Patch(Harmony harmony, MethodBase target, string prefix, string postfix)
        {
            if (target == null)
            {
                Logger.LogError("A game method was not found for " + (prefix ?? postfix) + "; the game may have updated.");
                return;
            }
            HarmonyMethod pre = prefix == null ? null : new HarmonyMethod(typeof(Patches), prefix);
            HarmonyMethod post = postfix == null ? null : new HarmonyMethod(typeof(Patches), postfix);
            if (post != null) post.priority = Priority.Last;
            harmony.Patch(target, pre, post, null, null, null);
        }

        // Modded Mercator variants can arrive a few seconds after a scene loads, so look again a few times.
        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            StartCoroutine(OfferRepeatedly());
        }

        private static IEnumerator OfferRepeatedly()
        {
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    if (Variant != null && Encyclopedia.i != null) MercatorLoad.Offer(Encyclopedia.i);
                }
                catch (Exception e)
                {
                    Log.LogError("Could not add the NK drone load: " + e);
                    yield break;
                }
                yield return new WaitForSecondsRealtime(2f);
            }
        }

        private void FixedUpdate()
        {
            if (Variant == null || UnitRegistry.allAircraft == null) return;
            for (int i = 0; i < UnitRegistry.allAircraft.Count; i++)
            {
                Aircraft a = UnitRegistry.allAircraft[i];
                if (a == null || a.disabled || a.definition != Variant || !a.IsServer) continue;
                if (a.GetComponent<KamikazeCore>() == null) a.gameObject.AddComponent<KamikazeCore>();
            }
        }

        // ---------------------------------------------------------------- building the variant

        internal static void Register(Encyclopedia book)
        {
            if (Variant != null && book.aircraft.Contains(Variant)) return;

            AircraftDefinition donor = null;
            foreach (AircraftDefinition d in book.aircraft)
                if (d != null && d.jsonKey == DonorKey) donor = d;
            if (donor == null || donor.unitPrefab == null)
            {
                Log.LogError("Could not find the Q-4D Hammerhead; NK not added.");
                return;
            }
            foreach (object item in book.IndexLookup)
            {
                UnitDefinition other = item as UnitDefinition;
                if (other == null || other.unitPrefab == null) continue;
                NetworkIdentity id = other.unitPrefab.GetComponent<NetworkIdentity>();
                if (id != null && id.PrefabHash == PrefabHash && other != Variant)
                {
                    Log.LogError("Network id clash with " + other.unitName + "; NK not added.");
                    return;
                }
            }

            if (Variant == null) Variant = Build(book, donor);
            Donor = donor;

            ((INetworkDefinition)Variant).LookupIndex = book.IndexLookup.Count;
            book.IndexLookup.Add(Variant);
            book.aircraft.Add(Variant);
            Encyclopedia.Lookup[Key] = Variant;
            Variant.CacheMass();
            Log.LogInfo("NK Nuclear Kamikaze added to the game.");
            try { MercatorLoad.Offer(book); }
            catch (Exception e) { Log.LogError("Could not add the NK drone load: " + e); }
        }

        private static AircraftDefinition Build(Encyclopedia book, AircraftDefinition donor)
        {
            GameObject vault = new GameObject("NK_Templates");
            vault.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(vault);

            GameObject prefab = UnityEngine.Object.Instantiate(donor.unitPrefab, vault.transform, false);
            prefab.name = Key;
            prefab.GetComponent<NetworkIdentity>().PrefabHash = PrefabHash;

            AircraftParameters parameters = UnityEngine.Object.Instantiate(donor.aircraftParameters);
            parameters.name = Key + "_Parameters";
            parameters.aircraftName = "NK Nuclear Kamikaze";

            AircraftDefinition def = UnityEngine.Object.Instantiate(donor);
            def.name = Key;
            def.jsonKey = Key;
            def.unitName = "NK Nuclear Kamikaze";
            def.code = "NK";
            def.description = "A Q-4D Hammerhead with every weapon removed. It carries a large flare load, a long-running "
                + "radar jammer and a small laser that shoots down incoming missiles. If it crashes or is destroyed, "
                + "it goes off like a GPO-N.";
            if (Price.Value >= 0f) def.value = Price.Value;
            def.aircraftParameters = parameters;
            def.unitPrefab = prefab;
            def.hideFlags = parameters.hideFlags = HideFlags.DontUnloadUnusedAsset;

            Aircraft aircraft = prefab.GetComponent<Aircraft>();
            AccessTools.Field(typeof(Unit), "definition").SetValue(aircraft, def);

            Disarm(aircraft, parameters);
            try { Defences(book, donor, prefab, aircraft); }
            catch (Exception e) { Log.LogError("Could not upgrade the countermeasures: " + e); }

            // The vault stays inactive, so the template never wakes; spawned copies do.
            prefab.SetActive(true);
            return def;
        }

        private static void Disarm(Aircraft aircraft, AircraftParameters parameters)
        {
            Loadout empty = new Loadout();
            HardpointSet[] sets = aircraft.weaponManager.hardpointSets;
            foreach (HardpointSet set in sets)
            {
                set.weaponOptions = new List<WeaponMount>();
                if (set.hardpoints != null)
                {
                    foreach (Hardpoint point in set.hardpoints)
                    {
                        if (point.BuiltInWeapons != null)
                            foreach (Weapon w in point.BuiltInWeapons) if (w != null) w.gameObject.SetActive(false);
                        point.BuiltInWeapons = new Weapon[0];
                        if (point.BuiltInTurrets != null)
                            foreach (Turret t in point.BuiltInTurrets) if (t != null) t.gameObject.SetActive(false);
                        point.BuiltInTurrets = new Turret[0];
                    }
                }
                empty.mounts.Add(Loadout.Mount.Empty);
            }
            empty.DebugCopyRuntimeToInspector();

            parameters.DefaultPlayerLoadout = empty;
            StandardLoadout standard = new StandardLoadout();
            standard.Name = "Kamikaze";
            standard.FuelRatio = parameters.DefaultFuelLevel;
            standard.loadout = empty;
            parameters.StandardLoadouts = new StandardLoadout[] { standard };
        }

        private static void Defences(Encyclopedia book, AircraftDefinition donor, GameObject prefab, Aircraft aircraft)
        {
            FlareEjector[] flares = prefab.GetComponentsInChildren<FlareEjector>(true);
            foreach (FlareEjector f in flares) f.ammo = Mathf.Max(1, Flares.Value / flares.Length);

            RadarJammer[] jammers = prefab.GetComponentsInChildren<RadarJammer>(true);
            PowerSupply supply = prefab.GetComponentInChildren<PowerSupply>(true);
            Log.LogInfo("Hammerhead has " + flares.Length + " flare ejector(s), " + jammers.Length
                + " jammer(s), capacitor: " + (supply != null));

            if (jammers.Length == 0 && supply != null)
            {
                foreach (AircraftDefinition other in book.aircraft)
                {
                    if (other == null || other.unitPrefab == null || other == donor) continue;
                    RadarJammer source = other.unitPrefab.GetComponentInChildren<RadarJammer>(true);
                    if (source == null) continue;
                    RadarJammer copy = prefab.AddComponent<RadarJammer>();
                    CopyFields(source, copy, typeof(RadarJammer));
                    CopyFields(source, copy, typeof(Countermeasure));
                    copy.aircraft = aircraft;
                    jammers = new RadarJammer[] { copy };
                    Log.LogInfo("Jammer copied from " + other.unitName + ".");
                    break;
                }
            }

            float boost = Mathf.Max(1f, EcmBoost.Value);
            foreach (RadarJammer j in jammers)
            {
                Scale(j, "capacitance", boost);
                Scale(j, "extraGenPower", boost);
            }
            if (supply != null) Scale(supply, "maxCharge", boost);
            if (flares.Length == 0 || jammers.Length == 0)
                Log.LogWarning("The NK is missing " + (flares.Length == 0 ? "flares" : "a jammer") + ".");
        }

        private static void CopyFields(object from, object to, Type type)
        {
            foreach (FieldInfo f in AccessTools.GetDeclaredFields(type))
            {
                if (f.IsStatic || f.IsInitOnly) continue;
                if (!f.IsPublic && !f.IsDefined(typeof(SerializeField), true) && f.Name != "threatTypes") continue;
                f.SetValue(to, f.GetValue(from));
            }
        }

        private static void Scale(object target, string field, float factor)
        {
            FieldInfo f = AccessTools.Field(target.GetType(), field);
            if (f != null) f.SetValue(target, (float)f.GetValue(target) * factor);
        }

        // ---------------------------------------------------------------- the bang

        internal static GameObject FindWarhead()
        {
            string wanted = "(" + Yield.Value + ")";
            foreach (WeaponMount m in Encyclopedia.i.weaponMounts)
            {
                if (m == null || m.mountName == null || m.info == null || m.info.weaponPrefab == null) continue;
                if (m.mountName.StartsWith("GPO-N") && m.mountName.Contains(wanted)
                    && m.info.weaponPrefab.GetComponent<Missile>() != null)
                    return m.info.weaponPrefab;
            }
            return null;
        }

        internal static IEnumerator Explode(Aircraft aircraft, Vector3 position, bool onGround)
        {
            GameObject bomb = FindWarhead();
            Spawner spawner = UnityEngine.Object.FindObjectOfType<Spawner>();
            if (bomb == null || spawner == null)
            {
                Log.LogError("Could not set off the NK: GPO-N " + Yield.Value + " not found.");
                yield break;
            }
            Missile missile = spawner.SpawnMissile(bomb, position, Quaternion.LookRotation(Vector3.down), Vector3.zero, null, aircraft);
            if (missile == null) yield break;
            missile.Arm();
            yield return new WaitForFixedUpdate();
            if (missile != null && !missile.disabled) missile.Detonate(Vector3.up, false, onGround);
            Log.LogInfo("NK detonated (GPO-N " + Yield.Value + ").");
        }
    }

    /// <summary>Copies of the stock Hammerhead drone loads that carry NKs instead.</summary>
    internal static class MercatorLoad
    {
        // stock mount -> NK copy
        private static readonly Dictionary<WeaponMount, WeaponMount> copies = new Dictionary<WeaponMount, WeaponMount>();
        private static readonly HashSet<string> reported = new HashSet<string>();
        private static GameObject vault;

        internal static void Offer(Encyclopedia book)
        {
            if (Encyclopedia.WeaponLookup == null || book.IndexLookup == null) return;

            foreach (AircraftDefinition carrier in book.aircraft)
            {
                if (carrier == null || carrier.unitPrefab == null || carrier == Plugin.Variant) continue;
                WeaponManager manager = carrier.unitPrefab.GetComponentInChildren<WeaponManager>(true);
                if (manager == null || manager.hardpointSets == null) continue;

                foreach (HardpointSet set in manager.hardpointSets)
                {
                    if (set == null || set.weaponOptions == null) continue;
                    List<WeaponMount> add = new List<WeaponMount>();
                    HashSet<int> sizes = new HashSet<int>();
                    foreach (WeaponMount option in set.weaponOptions)
                    {
                        // One NK load for each number of drones this station can carry.
                        int drones = Drones(option);
                        if (drones == 0 || !sizes.Add(drones)) continue;
                        WeaponMount copy = Copy(option);
                        Register(book, copy);
                        if (!set.weaponOptions.Contains(copy)) add.Add(copy);
                    }
                    foreach (WeaponMount copy in add)
                    {
                        set.weaponOptions.Add(copy);
                        if (reported.Add(carrier.unitName + "/" + set.name + "/" + copy.jsonKey))
                            Plugin.Log.LogInfo(copy.mountName + " available on " + carrier.unitName + ": " + set.name);
                    }
                }
            }
        }

        private static int Drones(WeaponMount mount)
        {
            if (mount == null || mount.prefab == null) return 0;
            int count = 0;
            foreach (MountedUnit unit in mount.prefab.GetComponentsInChildren<MountedUnit>(true))
                if (unit.definition == Plugin.Donor) count++;
            return count;
        }

        private static WeaponMount Copy(WeaponMount donor)
        {
            WeaponMount mount;
            if (copies.TryGetValue(donor, out mount)) return mount;

            if (vault == null)
            {
                vault = new GameObject("NK_Loads");
                vault.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(vault);
            }
            string key = "NK_" + donor.jsonKey;
            GameObject prefab = UnityEngine.Object.Instantiate(donor.prefab, vault.transform, false);
            prefab.name = key;

            WeaponInfo info = UnityEngine.Object.Instantiate(donor.info);
            info.name = key + "_info";
            info.weaponName = "NK Nuclear Kamikaze";
            info.shortName = "NK";
            info.description = Plugin.Variant.description;

            FieldInfo loadout = AccessTools.Field(typeof(MountedUnit), "loadout");
            foreach (MountedUnit unit in prefab.GetComponentsInChildren<MountedUnit>(true))
            {
                if (unit.definition != Plugin.Donor) continue;
                unit.definition = Plugin.Variant;
                unit.info = info;
                loadout.SetValue(unit, Plugin.Variant.aircraftParameters.DefaultPlayerLoadout);
            }
            prefab.SetActive(true);

            mount = UnityEngine.Object.Instantiate(donor);
            mount.name = key;
            mount.jsonKey = key;
            mount.prefab = prefab;
            mount.info = info;
            mount.description = info.description;
            mount.dontAutomaticallyAddToEncyclopedia = true;
            ((INetworkDefinition)mount).LookupIndex = null;
            mount.Initialize();
            // Initialize keeps the stock name on drone loads, so name it here.
            int drones = Drones(donor);
            mount.mountName = "NK Nuclear Kamikaze" + (drones > 1 ? " x" + drones : "");
            info.hideFlags = mount.hideFlags = HideFlags.DontUnloadUnusedAsset;
            copies.Add(donor, mount);
            return mount;
        }

        // Safe to repeat: the game rebuilds its lists when it reloads.
        private static void Register(Encyclopedia book, WeaponMount mount)
        {
            if (!book.weaponMounts.Contains(mount)) book.weaponMounts.Add(mount);
            if (!Encyclopedia.WeaponLookup.ContainsKey(mount.jsonKey)) Encyclopedia.WeaponLookup.Add(mount.jsonKey, mount);
            if (!book.IndexLookup.Contains(mount))
            {
                ((INetworkDefinition)mount).LookupIndex = book.IndexLookup.Count;
                book.IndexLookup.Add(mount);
            }
        }
    }

    internal static class Patches
    {
        private static readonly HashSet<int> safe = new HashSet<int>();

        internal static void AfterLoad(Encyclopedia __instance)
        {
            try { Plugin.Register(__instance); }
            catch (Exception e) { Plugin.Log.LogError("Could not add the NK: " + e); }
        }

        internal static void OfferInHangar(ref AircraftDefinition[] __result)
        {
            if (__result == null || Plugin.Variant == null) return;
            if (Array.IndexOf(__result, Plugin.Donor) < 0 || Array.IndexOf(__result, Plugin.Variant) >= 0) return;
            List<AircraftDefinition> list = new List<AircraftDefinition>(__result);
            list.Add(Plugin.Variant);
            __result = list.ToArray();
        }

        internal static void AllowInHangar(Hangar __instance, AircraftDefinition __0, ref bool __result)
        {
            if (Plugin.Variant != null && __0 == Plugin.Variant) __result = __instance.CanSpawnAircraft(Plugin.Donor);
        }

        // Landing and handing the airframe back must not level your own base.
        internal static void Returned(Aircraft __instance)
        {
            safe.Add(__instance.GetInstanceID());
        }

        internal static void Disabled(Aircraft __instance, bool __1)
        {
            if (!__1 || Plugin.Variant == null || __instance.definition != Plugin.Variant || !__instance.IsServer) return;
            if (!safe.Add(__instance.GetInstanceID())) return;   // returned, or already gone off
            bool onGround = __instance.radarAlt < 15f;
            Plugin.Instance.StartCoroutine(Plugin.Explode(__instance, __instance.transform.position + Vector3.up, onGround));
        }
    }

    /// <summary>Crash detection and the anti-missile laser for one spawned NK.</summary>
    public class KamikazeCore : MonoBehaviour
    {
        private Aircraft aircraft;
        private Missile target;
        private float born, burn, readyAt;
        private GameObject beam;
        private Renderer beamRenderer;
        private static FieldInfo warheadField;
        private readonly HuntState hunt = new HuntState();

        /// <summary>What this NK is currently going after, so that others pick something else.</summary>
        internal Unit Claim { get { return hunt.Active ? hunt.Target : null; } }

        // Take the AI's seat whenever no player is in it. That covers launch, and Drone Control handing back.
        private void Steer()
        {
            if (!Plugin.Hunt.Value || aircraft == null || aircraft.disabled) return;
            if (Time.timeSinceLevelLoad - born < Plugin.HuntDelay.Value) return;
            if (aircraft.pilots == null || aircraft.pilots.Length == 0) return;
            Pilot pilot = aircraft.pilots[0];
            if (pilot == null || pilot.dead || pilot.player != null) return;
            if (pilot.currentState == hunt || pilot.currentState == pilot.playerState) return;
            if (pilot.currentState == null || aircraft.radarAlt < 10f) return;   // still on the ground
            pilot.SwitchState(hunt);
        }

        private void Awake()
        {
            aircraft = GetComponent<Aircraft>();
            born = Time.timeSinceLevelLoad;
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (aircraft == null || aircraft.disabled || Time.timeSinceLevelLoad - born < 3f) return;
            if (collision.relativeVelocity.magnitude < Plugin.CrashSpeed.Value) return;
            aircraft.DisableUnit();
        }

        private void OnDestroy()
        {
            if (beam != null) Destroy(beam);
        }

        private void FixedUpdate()
        {
            Steer();
            if (aircraft == null || aircraft.disabled || Time.timeSinceLevelLoad < readyAt)
            {
                Show(false);
                return;
            }
            if (!Threatens(target))
            {
                target = Nearest();
                burn = 0f;
            }
            if (target == null)
            {
                Show(false);
                return;
            }

            Show(true);
            burn += Time.fixedDeltaTime;
            if (burn < Plugin.LaserDwell.Value) return;

            // Disarm first so a nuclear missile fizzles instead of going off next to us.
            if (warheadField == null) warheadField = AccessTools.Field(typeof(Missile), "warhead");
            object warhead = warheadField.GetValue(target);
            if (warhead != null) AccessTools.Field(warhead.GetType(), "Armed").SetValue(warhead, false);
            target.Detonate(-target.transform.forward, false, false);
            Plugin.Log.LogInfo("NK laser shot down a missile.");
            target = null;
            readyAt = Time.timeSinceLevelLoad + Plugin.LaserRecharge.Value;
            Show(false);
        }

        private bool Threatens(Missile m)
        {
            if (m == null || m.disabled || m.NetworkHQ == aircraft.NetworkHQ || m.rb == null) return false;
            Vector3 toUs = transform.position - m.transform.position;
            if (toUs.magnitude > Plugin.LaserRange.Value) return false;
            Vector3 ours = aircraft.rb != null ? aircraft.rb.linearVelocity : Vector3.zero;
            return Vector3.Angle(m.rb.linearVelocity - ours, toUs) < 45f;
        }

        private Missile Nearest()
        {
            Missile best = null;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < UnitRegistry.allUnits.Count; i++)
            {
                Missile m = UnitRegistry.allUnits[i] as Missile;
                if (!Threatens(m)) continue;
                float d = (m.transform.position - transform.position).sqrMagnitude;
                if (d < bestDistance) { best = m; bestDistance = d; }
            }
            return best;
        }

        private void LateUpdate()
        {
            if (beam == null || !beam.activeSelf || target == null) return;
            Vector3 origin = transform.position - transform.up * 0.6f;
            Vector3 line = target.transform.position - origin;
            beam.transform.position = origin;
            beam.transform.rotation = Quaternion.LookRotation(line);
            beam.transform.localScale = new Vector3(0.12f, 0.12f, line.magnitude);
            Material material = beamRenderer.material;
            material.SetVector("_WorldOffset", (Vector4)Datum.originPosition);
            material.SetColor("_Color", new Color(6000f, 300f, 200f, 1f));
        }

        private void Show(bool on)
        {
            if (on && beam == null) MakeBeam();
            if (beam != null && beam.activeSelf != on) beam.SetActive(on);
        }

        // Borrow the beam mesh and material from the stock laser.
        private void MakeBeam()
        {
            WeaponMount mount;
            if (!Encyclopedia.WeaponLookup.TryGetValue("laser_EW1", out mount) || mount.prefab == null) return;
            Laser laser = mount.prefab.GetComponentInChildren<Laser>(true);
            if (laser == null) return;
            Renderer source = (Renderer)AccessTools.Field(typeof(Laser), "beamRenderer").GetValue(laser);
            if (source == null) return;
            beam = Instantiate(source.gameObject);
            beam.name = "NK_Beam";
            foreach (Collider c in beam.GetComponentsInChildren<Collider>(true)) Destroy(c);
            beamRenderer = beam.GetComponent<Renderer>();
            beamRenderer.enabled = true;
            beam.SetActive(false);
        }
    }

    /// <summary>The AI for an unpiloted NK: find a spotted enemy, fly into it, go off.</summary>
    public class HuntState : PilotBaseState
    {
        private Unit target;
        private float nextSearch, closest = float.MaxValue;
        private Vector3 launchHeading;
        private GlobalPosition home;

        // countermeasures
        private Missile threat;
        private string seeker;
        private byte? station;
        private float flareTimer;
        private bool cmOn;

        internal Unit Target { get { return target; } }
        internal bool Active { get { return pilot != null && pilot.currentState == this; } }

        public HuntState()
        {
            stateDisplayName = "Kamikaze";
        }

        public override void EnterState(Pilot p)
        {
            pilot = p;
            aircraft = p.aircraft;
            controlInputs = aircraft.GetInputs();
            home = GlobalPositionExtensions.GlobalPosition(aircraft);
            launchHeading = aircraft.transform.forward;
            target = null;
            nextSearch = 0f;
            threat = null;
            cmOn = false;
        }

        public override void LeaveState()
        {
            Countermeasures(false);
            target = null;
            threat = null;
        }

        public override void UpdateState(Pilot p)
        {
        }

        public override void FixedUpdateState(Pilot p)
        {
            if (aircraft == null || aircraft.disabled || aircraft.autopilot == null || aircraft.NetworkHQ == null) return;
            Defend();

            if (Time.time >= nextSearch || (target != null && target.disabled))
            {
                nextSearch = Time.time + 2f;
                Unit found = Choose();
                if (found != target)
                {
                    target = found;
                    closest = float.MaxValue;
                    if (found != null) Plugin.Log.LogInfo("NK hunting " + found.unitName + ".");
                }
            }

            GlobalPosition pos = GlobalPositionExtensions.GlobalPosition(aircraft);
            GlobalPosition? known = target == null ? null : aircraft.NetworkHQ.GetKnownPosition(target);
            if (controlInputs != null)
            {
                controlInputs.throttle = 1f;
                controlInputs.brake = 0f;
            }

            if (!known.HasValue)
            {
                // nothing to hit yet: wait near the drop point
                Vector3 away = new Vector3(pos.x - home.x, 0f, pos.z - home.z);
                Vector3 around = away.magnitude < 1f ? launchHeading
                    : (Vector3.Cross(Vector3.up, away.normalized) - away.normalized * Mathf.Clamp((away.magnitude - 3000f) / 1000f, -1f, 1f)).normalized;
                Fly(new GlobalPosition(pos.x + around.x * 2000f, pos.y - aircraft.radarAlt + 600f, pos.z + around.z * 2000f), false, true, 600f);
                if (controlInputs != null) controlInputs.throttle = 0.7f;
                return;
            }

            GlobalPosition aim = known.Value;
            float distance = FastMath.Distance(pos, aim);

            // go off at the target, or at the closest point if about to sail past it
            float fuse = Plugin.Fuse.Value + target.maxRadius;
            bool passed = distance > closest + 20f && closest < fuse * 3f;
            closest = Mathf.Min(closest, distance);
            if ((distance < fuse || passed) && !FriendlyNear(aircraft.transform.position))
            {
                aircraft.DisableUnit();
                return;
            }
            if (passed) closest = float.MaxValue;   // held fire for a friendly: come round again

            float flat = new Vector2(aim.x - pos.x, aim.z - pos.z).magnitude;
            float dive = Mathf.Max(1200f, aircraft.speed * 6f);
            if (flat > dive)
            {
                // cruise low over the terrain towards it
                Vector3 toward = new Vector3(aim.x - pos.x, 0f, aim.z - pos.z).normalized;
                float ground = pos.y - aircraft.radarAlt;
                Fly(new GlobalPosition(pos.x + toward.x * 3000f, ground + Plugin.HuntAltitude.Value, pos.z + toward.z * 3000f),
                    false, true, Plugin.HuntAltitude.Value);
            }
            else
            {
                Fly(aim, true, false, 0f);
            }
        }

        private void Fly(GlobalPosition destination, bool attack, bool followTerrain, float height)
        {
            Autopilot ap = aircraft.autopilot;
            if (ap is AutopilotPlane)
            {
                ap.AutoAim(destination, attack, attack, false, attack ? 1f : 0.7f, attack ? 90f : 45f, followTerrain, height, Vector3.zero);
            }
            else
            {
                Vector3 line = destination - GlobalPositionExtensions.GlobalPosition(aircraft);
                ap.AutoAim(destination, height, line.normalized, Vector3.zero, followTerrain);
            }
        }

        // The closest spotted enemy, preferring ones that no other NK is already after.
        private Unit Choose()
        {
            FactionHQ hq = aircraft.NetworkHQ;
            List<Unit> claimed = new List<Unit>();
            foreach (Aircraft a in UnitRegistry.allAircraft)
            {
                if (a == null || a == aircraft || a.disabled || a.definition != Plugin.Variant || a.NetworkHQ != hq) continue;
                KamikazeCore other = a.GetComponent<KamikazeCore>();
                if (other != null && other.Claim != null) claimed.Add(other.Claim);
            }

            GlobalPosition pos = GlobalPositionExtensions.GlobalPosition(aircraft);
            Unit best = null;
            float bestScore = float.MaxValue;
            foreach (Unit unit in UnitRegistry.allUnits)
            {
                if (unit == null || unit.disabled || !(unit is GroundVehicle || unit is Ship || unit is Building)) continue;
                if (unit.NetworkHQ == null || unit.NetworkHQ == hq) continue;     // friendly or neutral
                GlobalPosition? known = hq.GetKnownPosition(unit);
                if (!known.HasValue) continue;                                    // not spotted
                float distance = FastMath.Distance(pos, known.Value);
                if (distance > Plugin.HuntRange.Value || FriendlyNear(unit.transform.position)) continue;

                float score = distance;
                foreach (Unit taken in claimed)
                    if (taken != null && Vector3.Distance(taken.transform.position, unit.transform.position) < 500f)
                    {
                        score += 1000000f;
                        break;
                    }
                if (unit == target) score -= 500f;   // don't dither between two similar targets
                if (score < bestScore) { best = unit; bestScore = score; }
            }
            return best;
        }

        private bool FriendlyNear(Vector3 point)
        {
            float radius = Plugin.FriendlyRadius.Value;
            if (radius < 0f) radius = Plugin.Yield.Value == "250kt" ? 3500f : 600f;
            if (radius <= 0f) return false;
            foreach (Unit unit in UnitRegistry.allUnits)
            {
                if (unit == null || unit.disabled || unit is Missile || unit.NetworkHQ != aircraft.NetworkHQ) continue;
                if (unit == aircraft) continue;
                Aircraft a = unit as Aircraft;
                if (a != null && a.definition == Plugin.Variant) continue;        // other NKs don't count
                if ((unit.transform.position - point).sqrMagnitude < radius * radius) return true;
            }
            return false;
        }

        // The stock AI normally works the flares and jammer, so this state has to do it.
        private void Defend()
        {
            Missile m = null;
            MissileWarning warning = aircraft.GetMissileWarningSystem();
            CountermeasureManager manager = aircraft.countermeasureManager;
            if (manager == null || warning == null || !warning.TryGetNearestIncoming(out m) || m == null || m.disabled)
            {
                Countermeasures(false);
                threat = null;
                return;
            }
            if (m != threat)
            {
                threat = m;
                seeker = manager.ChooseCountermeasure(m);
                station = string.IsNullOrEmpty(seeker) ? (byte?)null : manager.activeIndex;
                cmOn = false;       // choosing releases the trigger
            }
            if (!station.HasValue) return;
            bool on = true;
            if (seeker == "IR")     // flares in bursts
            {
                flareTimer += Time.fixedDeltaTime;
                if (flareTimer > 1.2f) flareTimer = 0f;
                on = flareTimer < 0.35f;
            }
            Countermeasures(on);
        }

        private void Countermeasures(bool on)
        {
            if (aircraft == null || aircraft.countermeasureManager == null) return;
            if (on)
            {
                if (!aircraft.countermeasureTrigger) aircraft.Countermeasures(true, station);
            }
            else if (cmOn)
            {
                aircraft.Countermeasures(false, aircraft.countermeasureManager.activeIndex);
            }
            cmOn = on;
        }
    }
}
