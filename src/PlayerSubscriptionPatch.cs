// PlayerSubscriptionPatch.cs

using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Unity.Collections;

namespace ToasterHeresMyMods;

public static class PlayerSubscriptionPatch
{
    private const float TimeoutSeconds = 10f;

    private class PendingPlayer
    {
        public ulong ClientId;
        public string Username;
        public int PlayerNumber;
        public ulong[] ModIds;
        public HashSet<ulong> PendingModIds;
        public DateTime ConnectionTime;
    }

    private static readonly Dictionary<ulong, PendingPlayer> pendingPlayers = new();
    private static readonly Dictionary<ulong, ItemDetails> modDetails = new();

    public static void Setup()
    {
        EventManager.Instance.AddEventListener("Event_Client_OnItemDetails", new Action<Dictionary<string, object>>(OnItemDetails));
    }

    public static void Destroy()
    {
        EventManager.Instance.RemoveEventListener("Event_Client_OnItemDetails", new Action<Dictionary<string, object>>(OnItemDetails));
        pendingPlayers.Clear();
    }

    private static void OnItemDetails(Dictionary<string, object> message)
    {
        ulong modId = (ulong)message["id"];
        string modTitle = (string)message["title"];
        string modDescription = (string)message["description"];
        string modPreviewUrl = (string)message["previewUrl"];

        modDetails[modId] = new ItemDetails
        {
            Title = modTitle,
            Description = modDescription,
            PreviewUrl = modPreviewUrl
        };

        // Only check players who were waiting for this specific mod
        List<ulong> playersToAnnounce = new();
        foreach (var kvp in pendingPlayers)
        {
            var pending = kvp.Value;
            if (pending.PendingModIds.Remove(modId) && pending.PendingModIds.Count == 0)
            {
                playersToAnnounce.Add(kvp.Key);
            }
        }

        foreach (ulong clientId in playersToAnnounce)
        {
            AnnouncePlayerMods(clientId);
        }

        // Also check for any timed-out players
        CheckForTimeouts();
    }

    private static void CheckForTimeouts()
    {
        DateTime now = DateTime.UtcNow;
        List<ulong> timedOutPlayers = new();

        foreach (var kvp in pendingPlayers)
        {
            if ((now - kvp.Value.ConnectionTime).TotalSeconds >= TimeoutSeconds)
            {
                timedOutPlayers.Add(kvp.Key);
            }
        }

        foreach (ulong clientId in timedOutPlayers)
        {
            var pending = pendingPlayers[clientId];
            Plugin.Log($"Timeout waiting for mod details for {pending.Username}, announcing with available info.");
            AnnouncePlayerMods(clientId);
        }
    }

    private static void AnnouncePlayerMods(ulong clientId)
    {
        if (!pendingPlayers.TryGetValue(clientId, out var pending))
            return;

        pendingPlayers.Remove(clientId);

        // Verify player is still connected
        Player player = PlayerManager.Instance.GetPlayerByClientId(clientId);
        if (player == null)
        {
            Plugin.Log($"Player {pending.Username} disconnected before mods could be announced.");
            return;
        }

        ulong[] modIds = pending.ModIds;
        UIChat chat = UIChat.Instance;

        if (modIds.Length == 0)
        {
            chat.Server_SendSystemChatMessage($"<size=14>{chat.WrapPlayerUsername(player)} has no mods.</size>");
            Plugin.Log($"#{pending.PlayerNumber} {pending.Username} has no mods.");
            return;
        }

        List<string> modNames = new();
        int localModCount = 0;

        foreach (ulong modId in modIds)
        {
            if (modId < 2500000000)
            {
                localModCount++;
            }
            else if (modDetails.TryGetValue(modId, out var details))
            {
                string title = !string.IsNullOrEmpty(details.Title) ? details.Title : "<i>Unknown private mod</i>";
                modNames.Add(title);
            }
            else
            {
                modNames.Add("<i>Unknown mod</i>");
            }
        }

        string output = string.Join(", ", modNames);
        if (localModCount > 0)
        {
            string localModText = $"{localModCount} local mod{(localModCount != 1 ? "s" : "")}";
            output = modNames.Count > 0 ? $"{output}, & {localModText}" : localModText;
        }

        string modCountText = $"{modIds.Length} mod{(modIds.Length != 1 ? "s" : "")}";
        chat.Server_SendSystemChatMessage($"<size=14>{chat.WrapPlayerUsername(player)} has {modCountText}: {output}</size>");
        Plugin.Log($"#{pending.PlayerNumber} {pending.Username} has {modCountText}: {output}");
    }

    [HarmonyPatch(typeof(Player), "Client_PlayerSubscriptionRpc")]
    public class PlayerClientPlayerSubscriptionRpcPatch
    {
        [HarmonyPostfix]
        public static void Client_PlayerSubscriptionRpcPostfix(Player __instance, FixedString32Bytes username,
            int number, PlayerHandedness handedness, FixedString32Bytes country,
            FixedString32Bytes visorAttackerBlueSkin, FixedString32Bytes visorAttackerRedSkin,
            FixedString32Bytes visorGoalieBlueSkin, FixedString32Bytes visorGoalieRedSkin, FixedString32Bytes mustache,
            FixedString32Bytes beard, FixedString32Bytes jerseyAttackerBlueSkin,
            FixedString32Bytes jerseyAttackerRedSkin, FixedString32Bytes jerseyGoalieBlueSkin,
            FixedString32Bytes jerseyGoalieRedSkin, FixedString32Bytes stickAttackerBlueSkin,
            FixedString32Bytes stickAttackerRedSkin, FixedString32Bytes stickGoalieBlueSkin,
            FixedString32Bytes stickGoalieRedSkin, FixedString32Bytes stickShaftAttackerBlueTapeSkin,
            FixedString32Bytes stickShaftAttackerRedTapeSkin, FixedString32Bytes stickShaftGoalieBlueTapeSkin,
            FixedString32Bytes stickShaftGoalieRedTapeSkin, FixedString32Bytes stickBladeAttackerBlueTapeSkin,
            FixedString32Bytes stickBladeAttackerRedTapeSkin, FixedString32Bytes stickBladeGoalieBlueTapeSkin,
            FixedString32Bytes stickBladeGoalieRedTapeSkin, int patreonLevel, int adminLevel,
            FixedString32Bytes steamId, ulong[] enabledModIds)
        {
            string playerUsername = username.ToString();
            ulong clientId = __instance.OwnerClientId;

            Plugin.Log($"Enabled mods by {playerUsername}: " +
                       $"{(enabledModIds.Length == 0 ? "None" : $"{steamId.ToString()}: {string.Join(", ", enabledModIds)}")}");

            // Find which mods we need to fetch (workshop mods not already cached)
            HashSet<ulong> modsToFetch = new();
            foreach (ulong modId in enabledModIds)
            {
                if (modId >= 2500000000 && !modDetails.ContainsKey(modId))
                {
                    modsToFetch.Add(modId);
                }
            }

            // Check for any timed-out players from previous connections
            CheckForTimeouts();

            // Store player info so we have it even if they disconnect.
            // IMPORTANT: We must copy enabledModIds with .ToArray() because the game
            // engine reuses the same array reference across multiple RPC calls. Without
            // the copy, by the time we announce (after fetching mod details), this array
            // could already contain a different player's mod IDs.
            pendingPlayers[clientId] = new PendingPlayer
            {
                ClientId = clientId,
                Username = playerUsername,
                PlayerNumber = number,
                ModIds = enabledModIds.ToArray(),
                PendingModIds = modsToFetch,
                ConnectionTime = DateTime.UtcNow
            };

            if (modsToFetch.Count > 0)
            {
                SteamWorkshopManager.Instance.GetItemDetails(modsToFetch.ToArray());
            }
            else
            {
                // All mods already cached, announce immediately
                AnnouncePlayerMods(clientId);
            }
        }
    }
}