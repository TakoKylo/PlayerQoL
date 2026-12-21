using System.Reflection;
using Unity.Collections;
using UnityEngine;

namespace PoncePuck.Keybinds
{
    public partial class KeybindRunner
    {
        internal void SafeEcho(string t)
        {
            Debug.Log("[PPKB] " + t);
            try
            {
                // ChatManager.AddChatMessage(ChatMessage) is the single local entry point for chat rows.
                var chatMgr = PoncePuck.Compat.Game.ChatManager;
                if (chatMgr != null)
                {
                    // CreateSystem stamps the message time; an unstamped row counts as already
                    // expired and would be faded out the moment it appears.
                    chatMgr.AddChatMessage(ChatMessage.CreateSystem(t));
                }
            }
            catch { }
        }
    }
}
