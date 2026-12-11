using System;
using System.Collections.Generic;
using System.IO;

namespace WindBot.Game
{
    /// <summary>
    /// ygo-llm-arena: deck files from outside WindBot's Decks folder, and the decklist actually played.
    ///
    /// DeckFile=&lt;path to .ydk&gt;  the bot plays this decklist (main/extra/side) instead of the executor's own file.
    ///                         Deck= still picks the executor (stock play logic), e.g. Deck=OldSchool.
    /// Every bot prints ARENA {"event":"deck","file":...,"main":[...],"extra":[...],"side":[...]} once when its deck
    /// is loaded, and ARENA {"event":"side",...} with the list it submits in each side-deck phase (Multirole best-of-3
    /// between games; WindBot does not side yet, so it is the unchanged list). The runner records both per match.
    /// </summary>
    public static class ArenaDeck
    {
        /// <summary>The deck to play: DeckFile when set (null when it cannot be read), else the executor's file.</summary>
        public static Deck Load(string executorDeck)
        {
            string file = Config.GetString("DeckFile", "");
            Deck deck;
            string shown;
            if (file.Length > 0)
            {
                string full = Path.GetFullPath(file);
                // Deck.Load combines AssetPath/Decks/ with name + ".ydk"; a rooted name replaces the folder part
                deck = Deck.Load(full.EndsWith(".ydk", StringComparison.OrdinalIgnoreCase) ? full.Substring(0, full.Length - 4) : full);
                shown = full;
                if (deck == null)
                    Emit("error", "\"reason\":" + ArenaJson.Write("DeckFile not readable: " + full));
            }
            else
            {
                deck = Deck.Load(executorDeck);
                shown = executorDeck;
            }
            if (deck != null)
                Emit("deck", "\"file\":" + ArenaJson.Write(shown) + "," + Lists(deck));
            return deck;
        }

        /// <summary>Reports the list submitted in a side-deck phase (CTOS_UPDATE_DECK after STOC_CHANGE_SIDE).</summary>
        public static void Sided(Deck deck)
        {
            if (deck != null)
                Emit("side", Lists(deck));
        }

        private static string Lists(Deck deck)
        {
            return "\"main\":" + ArenaJson.Write(new List<int>(deck.Cards)) +
                ",\"extra\":" + ArenaJson.Write(new List<int>(deck.ExtraCards)) +
                ",\"side\":" + ArenaJson.Write(new List<int>(deck.SideCards));
        }

        private static void Emit(string evt, string fields)
        {
            Console.WriteLine("ARENA {\"event\":\"" + evt + "\"," + fields + "}");
            Console.Out.Flush();
        }
    }
}
