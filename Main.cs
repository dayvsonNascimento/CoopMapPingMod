using BTD_Mod_Helper;
using BTD_Mod_Helper.Api.Coop;
using BTD_Mod_Helper.Api.Helpers;
using BTD_Mod_Helper.Api.ModOptions;
using BTD_Mod_Helper.Extensions;
using HarmonyLib;
using Il2CppAssets.Scripts.Unity;
using Il2CppAssets.Scripts.Unity.UI_New.InGame;
using Il2CppAssets.Scripts.Unity.UI_New.InGame.EmotesMenu.Emotes;
using Il2CppAssets.Scripts.Unity.Network;
using Il2CppNinjaKiwi.NKMulti;
using Il2CppNinjaKiwi.NKMulti.IO;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;

[assembly: MelonInfo(typeof(CoopMapPingMod.Main), "Coop Map Ping", "1.0.8", "dayss")]
[assembly: MelonGame("Ninja Kiwi", "BloonsTD6")]

namespace CoopMapPingMod;

public class Main : BloonsTD6Mod
{
    public const string MessageCode = "DayvsonMapPing.v1";
    public const string EmotePrefix = "DP1;";

    public static readonly ModSettingBool Enabled = new(true)
    {
        displayName = "Enable map pings",
        description = "Lets you mark a spot on the map. In solo, the ping is shown locally for testing. In co-op, only players with this mod can see it."
    };

    public static readonly ModSettingHotkey PingHotkey = new(KeyCode.Mouse2)
    {
        displayName = "Ping hotkey",
        description = "Default: middle mouse button. G is also bound as an alternate hotkey."
    };

    public static readonly ModSettingHotkey AlternatePingHotkey = new(KeyCode.G)
    {
        displayName = "Alternate ping hotkey",
        description = "Second ping key, useful if the middle mouse button is already in use."
    };

    public static readonly ModSettingDouble PingDuration = new(4.0)
    {
        displayName = "Ping duration (seconds)",
        min = 1.5,
        max = 10.0,
        slider = true
    };

    public static readonly ModSettingBool PrivateCoopOnly = new(true)
    {
        displayName = "Private co-op only",
        description = "Does not send pings in public matchmaking, which lowers the risk of an account flag."
    };

    private static readonly List<ActivePing> Pings = new();
    private static float _nextAllowedPingTime;
    private static GameObject? _canvasRoot;
    private static Sprite? _ringSprite;
    private static Font? _font;
    private static bool _drawErrorLogged;
    private static string? _lastReceivedKey;
    private static float _lastReceivedTime;
    private static bool _networkHookLogged;
    private static readonly HashSet<string> LoggedCodes = new();

    public override void OnApplicationStart()
    {
        LoggerInstance.Msg("Coop Map Ping loaded. Press middle mouse or G to mark the map.");
    }

    public override void OnMatchStart()
    {
        ClearPings();
    }

    public override void OnMatchEnd()
    {
        ClearPings();
    }

    public override void OnUpdate()
    {
        CleanupExpiredPings();
        UpdateMarkers();

        if (!Enabled || InGame.instance == null)
        {
            return;
        }

        if (PingHotkey.JustPressed() || AlternatePingHotkey.JustPressed() ||
            Input.GetKeyDown(KeyCode.G) || Input.GetMouseButtonDown(2))
        {
            TrySendPing();
        }
    }

    public override bool ActOnMessage(Message message)
    {
        return TryHandleMessage(message);
    }

    internal static bool TryHandleMessage(Message? message)
    {
        if (message == null)
        {
            return false;
        }

        if (!_networkHookLogged)
        {
            _networkHookLogged = true;
            Melon<Main>.Logger.Msg("Co-op network hook saw message " + message.code);
        }

        var pingMessage = Unwrap(message);
        if (pingMessage == null || !string.Equals(pingMessage.code, MessageCode, StringComparison.Ordinal))
        {
            LogUnexpectedCode(message, pingMessage);
            return false;
        }

        try
        {
            var payload = MessageUtils.ReadMessage<MapPingPayload>(pingMessage);
            if (payload != null)
            {
                var key = payload.PeerId + ":" + payload.SimX.ToString("0.00") + ":" + payload.SimY.ToString("0.00");
                if (key == _lastReceivedKey && Time.unscaledTime - _lastReceivedTime < 0.25f)
                {
                    return true;
                }

                _lastReceivedKey = key;
                _lastReceivedTime = Time.unscaledTime;
                payload.ScreenX = 0f;
                payload.ScreenY = 0f;
                AddPing(payload, useScreen: false);
                var screen = ScreenPosition(Pings[Pings.Count - 1]);
                Melon<Main>.Logger.Msg($"Ping received from {payload.PlayerName} at {screen.x:0},{screen.y:0}");
            }
        }
        catch (Exception ex)
        {
            Melon<Main>.Logger.Warning("Received an invalid ping: " + ex.Message);
        }

        return true;
    }

    private static Message? Unwrap(Message message)
    {
        if (!string.Equals(message.code, PeerTargetedMessage.CODE, StringComparison.Ordinal))
        {
            return message;
        }

        try
        {
            var envelope = message.TryCast<PeerTargetedMessage>();
            if (envelope == null && message.bytes != null)
            {
                envelope = new PeerTargetedMessage(message.bytes);
            }

            if (envelope?.Message == null)
            {
                Melon<Main>.Logger.Warning("Targeted co-op message had no inner ping.");
            }

            return envelope?.Message;
        }
        catch (Exception ex)
        {
            Melon<Main>.Logger.Warning("Could not read a targeted ping: " + ex.Message);
            return null;
        }
    }

    private static void LogUnexpectedCode(Message outer, Message? inner)
    {
        var code = inner?.code ?? outer.code;
        if (string.IsNullOrEmpty(code) || code is "GE" or "ECHO" or "ECHR" or "DC" or "PCM" or "MPM" or "JSRM")
        {
            return;
        }

        if (!LoggedCodes.Add(outer.code + ">" + code))
        {
            return;
        }

        Melon<Main>.Logger.Msg("Ignored co-op message " + outer.code + " / " + code);
    }

    private void TrySendPing()
    {
        if (Time.unscaledTime < _nextAllowedPingTime)
        {
            return;
        }

        var inGame = InGame.instance;
        if (inGame == null)
        {
            return;
        }

        if (PrivateCoopOnly && Game.instance != null && Game.instance.IsInPublicCoop())
        {
            LoggerInstance.Msg("Ping blocked in public co-op.");
            return;
        }

        var pointer = new Vector2(Input.mousePosition.x, Input.mousePosition.y);
        var sim = inGame.GetWorldFromPointer(pointer);
        var camera = inGame.sceneCamera;
        var unity = camera != null
            ? camera.ScreenToWorldPoint(new Vector3(pointer.x, pointer.y, Mathf.Abs(camera.transform.position.z)))
            : new Vector3(sim.x, sim.y, 0f);
        var payload = new MapPingPayload
        {
            SimX = sim.x,
            SimY = sim.y,
            UnityX = unity.x,
            UnityY = unity.y,
            UnityZ = unity.z,
            ScreenX = pointer.x,
            ScreenY = pointer.y,
            PlayerName = SafePlayerName(),
            PeerId = LocalPeerId()
        };

        AddPing(payload, useScreen: true);
        LoggerInstance.Msg($"Ping placed at {pointer.x:0},{pointer.y:0}");
        _nextAllowedPingTime = Time.unscaledTime + 0.35f;
        SendPing(payload);
    }

    internal static bool TryHandleEmotePing(int playerId, string? emoteId)
    {
        if (string.IsNullOrEmpty(emoteId) || !emoteId.StartsWith(EmotePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var parts = emoteId.Split(';');
            if (parts.Length < 7)
            {
                Melon<Main>.Logger.Warning("Ignored a ping emote with missing coordinates.");
                return true;
            }

            var payload = new MapPingPayload
            {
                PeerId = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                SimX = float.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture),
                SimY = float.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture),
                UnityX = float.Parse(parts[4], System.Globalization.CultureInfo.InvariantCulture),
                UnityY = float.Parse(parts[5], System.Globalization.CultureInfo.InvariantCulture),
                UnityZ = float.Parse(parts[6], System.Globalization.CultureInfo.InvariantCulture),
                PlayerName = parts.Length > 7 ? parts[7] : "Player " + playerId
            };

            if (payload.PeerId == LocalPeerId() || playerId == LocalPeerId())
            {
                return true;
            }

            var key = payload.PeerId + ":" + payload.SimX.ToString("0.00") + ":" + payload.SimY.ToString("0.00");
            if (key == _lastReceivedKey && Time.unscaledTime - _lastReceivedTime < 0.25f)
            {
                return true;
            }

            _lastReceivedKey = key;
            _lastReceivedTime = Time.unscaledTime;
            AddPing(payload, useScreen: false);
            var screen = ScreenPosition(Pings[Pings.Count - 1]);
            Melon<Main>.Logger.Msg($"Ping received from {payload.PlayerName} at {screen.x:0},{screen.y:0}");
        }
        catch (Exception ex)
        {
            Melon<Main>.Logger.Warning("Received an invalid ping emote: " + ex.Message);
        }

        return true;
    }

    private void SendPing(MapPingPayload payload)
    {
        var sentEmote = TrySendEmotePing(payload);
        var nkgi = FindNkgi();
        if (nkgi == null)
        {
            LoggerInstance.Msg(sentEmote
                ? "Ping sent through the co-op match."
                : "Ping kept local because this match is not connected to co-op.");
            return;
        }

        var peers = OtherPeerIds();
        var message = MessageUtils.CreateMessageEx(payload, MessageCode);
        var relay = nkgi.relayConnection;
        if (relay?.Writer == null)
        {
            LoggerInstance.Warning(sentEmote
                ? "Ping sent through the co-op match. The extra network ping was skipped because the connection is not ready."
                : "Ping was not sent because the co-op connection is not ready.");
            return;
        }

        try
        {
            foreach (var peer in peers)
            {
                nkgi.SendToPeer(peer, message);
            }

            nkgi.SendMessageEx(payload, code: MessageCode);
            relay.Send();
            LoggerInstance.Msg(peers.Count > 0
                ? "Ping sent to player " + string.Join(", ", peers) + " from player " + LocalPeerId() + "."
                : "Ping broadcast to the co-op match.");
        }
        catch (Exception ex)
        {
            LoggerInstance.Warning("Could not send ping: " + ex.Message);
        }
    }

    private bool TrySendEmotePing(MapPingPayload payload)
    {
        try
        {
            var bridge = InGame.instance?.bridge;
            if (bridge == null || InGame.instance?.coopGame == null)
            {
                return false;
            }

            var name = (payload.PlayerName ?? "Player").Replace(';', ',');
            var emoteId = string.Join(";",
                "DP1",
                payload.PeerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                payload.SimX.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                payload.SimY.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                payload.UnityX.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                payload.UnityY.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                payload.UnityZ.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                name);
            bridge.SendEmote(bridge.GetInputId(), payload.PeerId, emoteId);
            LoggerInstance.Msg("Ping sent through the co-op match.");
            return true;
        }
        catch (Exception ex)
        {
            LoggerInstance.Warning("Could not send ping through the co-op match: " + ex.Message);
            return false;
        }
    }

    private static NKMultiGameInterface? FindNkgi()
    {
        try
        {
            var matchNkgi = InGame.instance?.coopGame?.TryCast<Btd6CoopGameNetworked>()?.Connection?.Connection?.NKGI;
            if (matchNkgi != null)
            {
                return matchNkgi;
            }
        }
        catch
        {
            // ignored
        }

        try
        {
            if (Instances.NKGI != null)
            {
                return Instances.NKGI;
            }
        }
        catch
        {
            // ignored
        }

        try
        {
            var fromGame = Game.instance?.GetNkGI();
            if (fromGame != null)
            {
                return fromGame;
            }
        }
        catch
        {
            // ignored
        }

        try
        {
            return Game.instance?.GetCoopLobbyConnection()?.Connection?.NKGI;
        }
        catch
        {
            return null;
        }
    }

    private static int LocalPeerId()
    {
        try
        {
            var coop = InGame.instance?.coopGame;
            if (coop != null)
            {
                return coop.OwnPlayerNumber;
            }
        }
        catch
        {
            // ignored
        }

        try
        {
            return FindNkgi()?.PeerID ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private static List<int> OtherPeerIds()
    {
        var peers = new List<int>();
        var self = LocalPeerId();
        Il2CppSystem.Collections.Generic.Dictionary<byte, CoopPlayerInfo>? players = null;
        try
        {
            players = InGame.instance?.coopGame?.TryCast<Btd6CoopGameNetworked>()?.PlayersInfo;
        }
        catch
        {
            players = null;
        }

        for (var peer = 1; peer <= 4; peer++)
        {
            if (peer == self)
            {
                continue;
            }

            if (players != null && !players.ContainsKey((byte)peer))
            {
                continue;
            }

            peers.Add(peer);
        }

        return peers;
    }

    private static void AddPing(MapPingPayload payload, bool useScreen)
    {
        for (var i = Pings.Count - 1; i >= 0; i--)
        {
            if (Pings[i].PeerId == payload.PeerId)
            {
                DestroyMarker(Pings[i]);
                Pings.RemoveAt(i);
            }
        }

        var ping = new ActivePing
        {
            SimX = payload.SimX,
            SimY = payload.SimY,
            UnityX = payload.UnityX,
            UnityY = payload.UnityY,
            UnityZ = payload.UnityZ,
            ScreenX = payload.ScreenX,
            ScreenY = payload.ScreenY,
            PlayerName = string.IsNullOrWhiteSpace(payload.PlayerName) ? "Player" : payload.PlayerName,
            PeerId = payload.PeerId,
            UseScreen = useScreen,
            CreatedAt = Time.unscaledTime,
            Color = ColorForPeer(payload.PeerId)
        };

        try
        {
            ping.Marker = CreateMarker(ping);
        }
        catch (Exception ex)
        {
            if (!_drawErrorLogged)
            {
                MelonLogger.Warning("Could not draw ping: " + ex);
                _drawErrorLogged = true;
            }
        }

        Pings.Add(ping);
    }

    private static GameObject CreateMarker(ActivePing ping)
    {
        EnsureCanvas();
        var marker = new GameObject("CoopMapPing");
        marker.transform.SetParent(_canvasRoot!.transform, false);

        var rect = marker.AddComponent<RectTransform>();
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.zero;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(96f, 96f);
        rect.anchoredPosition = ScreenPosition(ping);

        var image = marker.AddComponent<Image>();
        image.sprite = RingSprite();
        image.color = ping.Color;
        image.raycastTarget = false;

        var labelObject = new GameObject("PingLabel");
        labelObject.transform.SetParent(marker.transform, false);
        var labelRect = labelObject.AddComponent<RectTransform>();
        labelRect.anchorMin = new Vector2(0.5f, 1f);
        labelRect.anchorMax = new Vector2(0.5f, 1f);
        labelRect.pivot = new Vector2(0.5f, 0f);
        labelRect.anchoredPosition = new Vector2(0f, 8f);
        labelRect.sizeDelta = new Vector2(220f, 32f);

        var label = labelObject.AddComponent<Text>();
        label.font = PingFont();
        label.fontSize = 22;
        label.alignment = TextAnchor.MiddleCenter;
        label.color = ping.Color;
        label.text = ping.PlayerName;
        label.raycastTarget = false;
        label.horizontalOverflow = HorizontalWrapMode.Overflow;
        label.verticalOverflow = VerticalWrapMode.Overflow;

        return marker;
    }

    private static void UpdateMarkers()
    {
        var duration = Mathf.Max(0.1f, (float)PingDuration);
        foreach (var ping in Pings)
        {
            if (ping.Marker == null)
            {
                continue;
            }

            var age = Time.unscaledTime - ping.CreatedAt;
            var t = Mathf.Clamp01(age / duration);
            var scale = 1f + Mathf.Sin(age * 10f) * 0.08f + t * 0.35f;
            ping.Marker.transform.localScale = new Vector3(scale, scale, 1f);

            var rect = ping.Marker.GetComponent<RectTransform>();
            if (rect != null)
            {
                rect.anchoredPosition = ScreenPosition(ping);
            }

            var image = ping.Marker.GetComponent<Image>();
            if (image != null)
            {
                var color = ping.Color;
                color.a = 1f - t;
                image.color = color;
            }
        }
    }

    private static Vector2 ScreenPosition(ActivePing ping)
    {
        if (ping.UseScreen)
        {
            return new Vector2(ping.ScreenX, ping.ScreenY);
        }

        var camera = InGame.instance?.sceneCamera;
        if (camera != null)
        {
            var world = new Vector3(ping.UnityX, ping.UnityY, ping.UnityZ);
            if (world.sqrMagnitude < 0.001f)
            {
                world = new Vector3(ping.SimX, ping.SimY, 0f);
            }

            var screen = camera.WorldToScreenPoint(world);
            if (screen.z < 0f)
            {
                screen = camera.WorldToScreenPoint(new Vector3(ping.SimX, ping.SimY, ping.UnityZ));
            }

            if (screen.z >= 0f)
            {
                return new Vector2(screen.x, screen.y);
            }
        }

        return new Vector2(ping.ScreenX, ping.ScreenY);
    }

    private static void CleanupExpiredPings()
    {
        var duration = (float)PingDuration;
        for (var i = Pings.Count - 1; i >= 0; i--)
        {
            if (Time.unscaledTime - Pings[i].CreatedAt > duration)
            {
                DestroyMarker(Pings[i]);
                Pings.RemoveAt(i);
            }
        }
    }

    private static void ClearPings()
    {
        foreach (var ping in Pings)
        {
            DestroyMarker(ping);
        }

        Pings.Clear();
    }

    private static void DestroyMarker(ActivePing ping)
    {
        if (ping.Marker != null)
        {
            UnityEngine.Object.Destroy(ping.Marker);
            ping.Marker = null;
        }
    }

    private static void EnsureCanvas()
    {
        if (_canvasRoot != null)
        {
            return;
        }

        _canvasRoot = new GameObject("CoopMapPingCanvas");
        UnityEngine.Object.DontDestroyOnLoad(_canvasRoot);
        var canvas = _canvasRoot.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 32000;
    }

    private static Sprite RingSprite()
    {
        if (_ringSprite != null)
        {
            return _ringSprite;
        }

        const int size = 128;
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            name = "CoopMapPingRing"
        };

        var pixels = new Color[size * size];
        var center = (size - 1) * 0.5f;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x - center;
                var dy = y - center;
                var distance = Mathf.Sqrt(dx * dx + dy * dy);
                if (distance is > 42f and < 56f || distance < 10f)
                {
                    pixels[y * size + x] = Color.white;
                }
                else if (distance is > 38f and < 60f)
                {
                    pixels[y * size + x] = new Color(1f, 1f, 1f, 0.35f);
                }
                else
                {
                    pixels[y * size + x] = Color.clear;
                }
            }
        }

        texture.SetPixels(pixels);
        texture.Apply(false, false);
        _ringSprite = Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f), 100f);
        return _ringSprite;
    }

    private static Font PingFont()
    {
        if (_font != null)
        {
            return _font;
        }

        _font = Font.CreateDynamicFontFromOSFont("Arial", 22);
        return _font;
    }

    private static Color ColorForPeer(int peerId)
    {
        return peerId switch
        {
            1 => new Color(228f / 255f, 65f / 255f, 29f / 255f),
            2 => new Color(20f / 255f, 117f / 255f, 236f / 255f),
            3 => new Color(255f / 255f, 204f / 255f, 0f / 255f),
            4 => new Color(30f / 255f, 177f / 255f, 0f / 255f),
            _ => new Color(228f / 255f, 65f / 255f, 29f / 255f)
        };
    }

    private static string SafePlayerName()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Game.LiNKDisplayName))
            {
                return Game.LiNKDisplayName;
            }
        }
        catch
        {
            // ignored
        }

        return "Player";
    }

    private sealed class ActivePing
    {
        public float SimX;
        public float SimY;
        public float UnityX;
        public float UnityY;
        public float UnityZ;
        public float ScreenX;
        public float ScreenY;
        public string PlayerName = "Player";
        public int PeerId;
        public bool UseScreen;
        public float CreatedAt;
        public Color Color;
        public GameObject? Marker;
    }
}

public class MapPingPayload
{
    public float SimX { get; set; }
    public float SimY { get; set; }
    public float UnityX { get; set; }
    public float UnityY { get; set; }
    public float UnityZ { get; set; }
    public float ScreenX { get; set; }
    public float ScreenY { get; set; }
    public string PlayerName { get; set; } = "Player";
    public int PeerId { get; set; }
}

[HarmonyPatch(typeof(MessageReader), nameof(MessageReader.Read))]
internal static class PingReceivePatch
{
    private static void Postfix(Message __result)
    {
        try
        {
            Main.TryHandleMessage(__result);
        }
        catch (Exception ex)
        {
            Melon<Main>.Logger.Warning("Could not read a ping from the network: " + ex.Message);
        }
    }
}

[HarmonyPatch(typeof(NKMultiConnection), nameof(NKMultiConnection.Receive))]
internal static class PingQueuePatch
{
    private static void Postfix(NKMultiConnection __instance)
    {
        try
        {
            var queue = __instance.ReceiveQueue;
            if (queue == null || queue.Count == 0)
            {
                return;
            }

            var count = queue.Count;
            for (var i = 0; i < count; i++)
            {
                var message = queue.Dequeue();
                if (!Main.TryHandleMessage(message))
                {
                    queue.Enqueue(message);
                }
            }
        }
        catch (Exception ex)
        {
            Melon<Main>.Logger.Warning("Could not scan the co-op receive queue: " + ex.Message);
        }
    }
}

[HarmonyPatch(typeof(EmotePlayerUi), nameof(EmotePlayerUi.ShowEmote))]
internal static class PingEmotePatch
{
    private static bool Prefix(string emoteId, int playerId)
    {
        try
        {
            return !Main.TryHandleEmotePing(playerId, emoteId);
        }
        catch (Exception ex)
        {
            Melon<Main>.Logger.Warning("Could not read a ping emote: " + ex.Message);
            return true;
        }
    }
}
