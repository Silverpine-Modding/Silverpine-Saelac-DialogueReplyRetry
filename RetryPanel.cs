using System;
using System.Threading.Tasks;
using Silverpine.ModdingTools;
using UnityEngine;
using UnityEngine.UI;

namespace DialogueReplyRetry;

internal sealed class RetryPanel : MonoBehaviour
{
    private static RetryPanel? active;
    private readonly TaskCompletionSource<bool> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<bool>? current;
    private bool closed;
    internal static bool Waiting => active != null && !active.closed;
    internal static void Dismiss() => active?.Choose(false);

    internal static Task<bool> Ask(string name, Exception error, Func<bool> current)
    {
        if (!current() || InventoryUI.Instance == null) return Task.FromResult(false);
        ModOverlay? ui = null;
        try
        {
            Dismiss();
            var inventory = InventoryUI.Instance;
            var template = ModUi.GetInventoryButtonTemplate(inventory);
            if (template == null) return Task.FromResult(false);
            ui = ModUi.CreateOverlay(inventory, "Retry NPC reply", new Vector2(700, 236), sortingOrder: 9000);
            var panel = ui.Root.AddComponent<RetryPanel>();
            active = panel; panel.current = current;
            var shade = new GameObject("Block underlying clicks", typeof(RectTransform), typeof(Image));
            shade.transform.SetParent(ui.Root.transform, false);
            shade.transform.SetAsFirstSibling();
            var rect = (RectTransform)shade.transform;
            rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = rect.offsetMax = Vector2.zero;
            shade.GetComponent<Image>().color = new Color(0,0,0,0.45f);
            var title = ModUi.CloneTitle(template, ui.Panel.transform, "", 120);
            title.richText = false; title.enableWordWrapping = true; title.enableAutoSizing = true;
            title.fontSizeMin = 15; title.fontSizeMax = 31;
            title.text = name + "'s reply failed. Retry this turn with the same prompt?";
            Place(title.rectTransform, 0, 38, 648, 116);
            var retry = ModUi.CloneButton(template, ui.Panel.transform, "Retry this reply", () => panel.Choose(true));
            var cancel = ModUi.CloneButton(template, ui.Panel.transform, "Stop retrying", () => panel.Choose(false));
            Place((RectTransform)retry.transform, -152, -64, 280, 52);
            Place((RectTransform)cancel.transform, 152, -64, 280, 52);
            Plugin.Log.LogWarning("NPC reply failed (" + error.GetType().Name + "); no further request until you choose.");
            return panel.answer.Task;
        }
        catch (Exception ex)
        {
            ui?.Destroy(); Dismiss();
            Plugin.Log.LogWarning("Unable to show retry controls: " + ex.GetType().Name);
            return Task.FromResult(false);
        }
    }

    private static void Place(RectTransform r, float x, float y, float w, float h)
    {
        r.anchorMin = r.anchorMax = r.pivot = new Vector2(.5f,.5f);
        r.anchoredPosition = new Vector2(x,y); r.sizeDelta = new Vector2(w,h);
    }

    private void Update() { if (current != null && !current()) Choose(false); }
    private void Choose(bool retry)
    {
        if (closed) return;
        closed = true;
        if (ReferenceEquals(active, this)) active = null;
        gameObject.SetActive(false);
        answer.TrySetResult(retry);
        Destroy(gameObject);
    }
    private void OnDestroy()
    {
        if (ReferenceEquals(active, this)) active = null;
        answer.TrySetResult(false);
    }
}
