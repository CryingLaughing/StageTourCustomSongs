using System;
using System.Collections.Generic;
using Gilzoide.FlexUi;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace StageTourCustomSongs;

internal sealed class NativeLibraryView : IDisposable
{
    internal enum Page { Library, Browser, Issues, Options }

    private static readonly Color Accent = new(0.42f, 0.77f, 1f, 1f);
    private static readonly Color Selected = new(0.15f, 0.43f, 0.76f, 0.9f);
    private static readonly Color Idle = new(0.10f, 0.19f, 0.31f, 0.96f);
    private readonly Transform rowTemplate;
    private readonly RectTransform rowArea;
    private readonly TMP_Text title;
    private readonly TMP_Text subtitle;
    private readonly TMP_Text status;
    private readonly TMP_Text substatus;
    private readonly TMP_Text chartDetails;
    private readonly TMP_InputField input;
    private readonly Scrollbar scrollbar;
    private readonly RectTransform pathLabel;
    private readonly RowControl pathAdd;
    private readonly RowControl[] controls;
    private int maximumScroll;
    private int firstVisible;
    private Page page;

    internal NativeLibraryView(Action<int> select, Action<int> scroll, Action addPath, Action<string> textChanged)
    {
        var settings = SettingsEntry.SettingsPaneTemplate;
        rowTemplate = SettingsEntry.RowTemplate;
        var headerTemplate = settings?.Find("TitleSection");
        var parent = SettingsEntry.SettingsPaneParent;
        if (!parent || !rowTemplate || !headerTemplate)
            throw new InvalidOperationException("Stage Tour's native menu templates could not be located.");

        var root = NewPanel("Stage Tour Custom Songs Pane");
        Root = root.gameObject;
        Root.SetActive(false);
        root.SetParent(parent, false);
        Position(root, 0f, 0f, 1f, 1f);
        try
        {
            root.gameObject.AddComponent<HierarchicalNavGroup>();

            var heading = Object.Instantiate(headerTemplate.gameObject, root, false);
            heading.name = "TitleSection";
            FreezeStyle(heading);
            title = heading.transform.Find("Title").GetComponent<TMP_Text>();
            subtitle = heading.transform.Find("Subtitle").GetComponent<TMP_Text>();
            status = MakeLabel("Status", root, 24, Accent, wrap: true);
            status.alignment = TextAlignmentOptions.TopLeft;
            substatus = MakeLabel("Status Detail", root, 22, Color.white);
            chartDetails = MakeLabel("Chart Details", root, 22, Accent);
            rowArea = NewPanel("Rows", root);
            rowArea.gameObject.AddComponent<Image>().color = Color.clear;
            var wheel = new EventTrigger.Entry { eventID = EventTriggerType.Scroll };
            wheel.callback.AddListener(DelegateSupport.ConvertDelegate<UnityAction<BaseEventData>>(
                (Action<BaseEventData>)(value =>
                {
                    var delta = value.Cast<PointerEventData>().scrollDelta.y;
                    if (Math.Abs(delta) > .01f)
                        scroll(firstVisible - 3 * Math.Sign(delta));
                })));
            rowArea.gameObject.AddComponent<EventTrigger>().triggers.Add(wheel);
            controls = new RowControl[7];
            for (var index = 0; index < controls.Length; index++)
            {
                var visibleIndex = index;
                controls[index] = MakeRow($"Row {index + 1}", rowArea, () => select(visibleIndex));
                Position(controls[index].Rect, 0, 1f - (index + .91f) / controls.Length, .973f, 1f - index / (float)controls.Length);
            }

            var stockScrollbar = settings.Find("Scrollbar");
            if (stockScrollbar)
            {
                var track = Object.Instantiate(stockScrollbar.gameObject, rowArea, false);
                track.name = "Scrollbar";
                FreezeStyle(track);
                Position(Rect(track.transform), .983f, .03f, .999f, 1f);
                scrollbar = track.GetComponent<Scrollbar>();
                scrollbar.onValueChanged = new Scrollbar.ScrollEvent();
                scrollbar.onValueChanged.AddListener(DelegateSupport.ConvertDelegate<UnityAction<float>>(
                    (Action<float>)(value => scroll((int)Math.Round((1 - value) * maximumScroll)))));
            }

            var field = NewPanel("Folder Path", root);
            var fieldSkin = MakeRow("Field Style", field, null);
            fieldSkin.Set("", null, false, true, false, false);
            Position(fieldSkin.Rect, 0, 0, 1, 1);
            var hitArea = field.gameObject.AddComponent<Image>();
            hitArea.color = new Color(1, 1, 1, 0);
            input = field.gameObject.AddComponent<TMP_InputField>();
            var textViewport = NewPanel("Text Area", field);
            Position(textViewport, .023f, .05f, .977f, .95f);
            textViewport.gameObject.AddComponent<RectMask2D>();
            var fieldText = MakeLabel("Text", textViewport, 23, Color.white);
            Position(Rect(fieldText.transform), 0, 0, 1, 1);
            var placeholder = MakeLabel("Placeholder", textViewport, 23,
                new Color(.68f, .76f, .86f, 1));
            placeholder.text = "Paste or type a full folder path";
            Position(Rect(placeholder.transform), 0, 0, 1, 1);
            input.targetGraphic = hitArea;
            input.transition = Selectable.Transition.None;
            input.textViewport = textViewport;
            input.textComponent = fieldText;
            input.placeholder = placeholder;
            input.characterLimit = 4096;
            input.onValueChanged.AddListener(DelegateSupport.ConvertDelegate<UnityAction<string>>((Action<string>)(value =>
            {
                textChanged(value);
                UpdatePathAction(value);
            })));
            var label = MakeLabel("Folder Path Label", root, 21, Accent);
            label.text = "Enter a folder path";
            pathLabel = Rect(label.transform);
            Position(pathLabel, .035f, .808f, .953f, .849f);
            pathAdd = MakeRow("Add Path", root, addPath);
            Position(pathAdd.Rect, .784f, .752f, .965f, .803f);
            pathAdd.Label.alignment = TextAlignmentOptions.Center;
            input.onSubmit.AddListener(DelegateSupport.ConvertDelegate<UnityAction<string>>((Action<string>)(_ => addPath())));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal GameObject Root { get; }
    internal int Capacity => controls.Length;
    internal bool HasTextFocus => input && input.isFocused;

    internal bool LeaveTextField()
    {
        if (!HasTextFocus)
            return false;
        input.DeactivateInputField();
        return true;
    }

    internal void SetPage(Page next, string heading, string caption, string feedback = "", string fieldValue = "", string detail = "", string chart = null)
    {
        page = next;
        title.text = heading;
        subtitle.text = caption;
        SetFeedback(feedback, detail);
        chartDetails.text = chart ?? "";
        var editing = next == Page.Browser;
        if (input.gameObject.activeSelf != editing)
            input.gameObject.SetActive(editing);
        if (pathLabel)
        {
            pathLabel.gameObject.SetActive(next == Page.Browser);
            pathAdd.Rect.gameObject.SetActive(next == Page.Browser);
        }
        if (editing)
        {
            if (!string.Equals(input.text, fieldValue, StringComparison.Ordinal))
                input.SetTextWithoutNotify(fieldValue);
            UpdatePathAction(fieldValue);
        }

        const float left = .035f;
        const float right = .965f;
        Position(Rect(input.transform), left, .752f, .771f, .803f);
        Position(Rect(status.transform), left, editing ? .660f : .731f,
            right, editing ? .735f : .832f);
        Position(Rect(substatus.transform), left, .681f, right, .726f);
        Position(Rect(chartDetails.transform), left, .631f, right, .676f);
        // Options has no scan status. Move its rows up without changing their height.
        if (next == Page.Options)
            Position(rowArea, left, .261f, right, .849f);
        else
            Position(rowArea, left, .085f, right, editing ? .654f : string.IsNullOrEmpty(chart) ? .673f : .625f);
    }

    internal void SetFeedback(string feedback, string detail)
    {
        status.text = feedback;
        substatus.text = detail;
    }

    private void UpdatePathAction(string value)
    {
        pathAdd?.Set("Add Path", null, false, true, !string.IsNullOrWhiteSpace(value), false);
    }

    internal void UpdateRows(IReadOnlyList<LibraryMenu.Row> rows, int focus, int first)
    {
        firstVisible = first;
        maximumScroll = Math.Max(0, rows.Count - Capacity);
        if (scrollbar)
        {
            var visible = maximumScroll > 0;
            if (scrollbar.gameObject.activeSelf != visible)
                scrollbar.gameObject.SetActive(visible);
            if (visible)
            {
                var size = Math.Max(.045f, Capacity / (float)rows.Count);
                if (!Mathf.Approximately(scrollbar.size, size))
                    scrollbar.size = size;
                scrollbar.SetValueWithoutNotify(1 - first / (float)maximumScroll);
            }
        }

        for (var slot = 0; slot < controls.Length; slot++)
        {
            var index = first + slot;
            var control = controls[slot];
            if (index >= rows.Count)
            {
                control.Rect.gameObject.SetActive(false);
                continue;
            }
            var row = rows[index];
            control.Set(row.Label, row.Detail, index == focus, row.Checked, row.Action is not null, page == Page.Issues, row.Value);
            control.Rect.gameObject.SetActive(true);
        }

    }

    public void Dispose()
    {
        if (Root)
        {
            Root.SetActive(false);
            Object.Destroy(Root);
        }
    }

    private RowControl MakeRow(string name, Transform parent, Action action)
    {
        var row = Object.Instantiate(rowTemplate.gameObject, parent, false);
        row.name = name;
        FreezeStyle(row);
        row.GetComponent<ButtonNavigatable>().enabled = false;
        var rect = Rect(row.transform);
        var idle = RowGraphic(rect, "Idle Background", Idle);
        var selected = RowGraphic(rect, "Selected Background", Selected);
        var outline = RowGraphic(rect, "Selection Highlight", Accent);
        rect.Find("Held Background").gameObject.SetActive(false);
        var label = rect.Find("Text").GetComponent<TMP_Text>();
        ConfigureLabel(label, 25, Color.white);
        var detail = MakeLabel("Detail", rect, 20, Accent);
        var button = row.AddComponent<Button>();
        button.transition = Selectable.Transition.None;
        button.targetGraphic = idle;
        idle.raycastTarget = action is not null;
        if (action is not null)
            button.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(action));
        var control = new RowControl(rect, label, detail, idle, selected, outline, button);
        control.Set("", null, false, false, action is not null, false);
        return control;
    }

    private static Graphic RowGraphic(Transform row, string name, Color color)
    {
        var graphic = row.Find(name).GetComponent<Graphic>();
        Position(Rect(graphic.transform), 0, 0, 1, 1);
        graphic.color = color;
        graphic.raycastTarget = false;
        return graphic;
    }

    private TMP_Text MakeLabel(string name, Transform parent, int fontSize, Color color, bool wrap = false)
    {
        var copy = Object.Instantiate(rowTemplate.Find("Text").gameObject, parent, false);
        copy.name = name;
        FreezeStyle(copy);
        var label = copy.GetComponent<TMP_Text>();
        ConfigureLabel(label, fontSize, color);
        label.enableWordWrapping = wrap;
        return label;
    }

    private static void ConfigureLabel(TMP_Text label, int fontSize, Color color)
    {
        if (label.font)
            label.font = LibraryFonts.ForMenu(label.font);
        label.color = color;
        label.alignment = TextAlignmentOptions.Left;
        label.enableAutoSizing = false;
        label.fontSize = fontSize;
        label.enableWordWrapping = false;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.richText = false;
        label.raycastTarget = false;
    }

    private static void FreezeStyle(GameObject root)
    {
        foreach (var layout in root.GetComponentsInChildren<FlexLayout>(true))
            layout.enabled = false;
        foreach (var localizer in root.GetComponentsInChildren<LocalizeText>(true))
            localizer.enabled = false;
        foreach (var color in root.GetComponentsInChildren<ColorStyler>(true))
            color.enabled = false;
    }

    internal static RectTransform NewPanel(string name, Transform parent = null)
    {
        var panel = new GameObject(name, new Il2CppReferenceArray<Il2CppSystem.Type>(new[] { Il2CppType.Of<RectTransform>() }));
        var rect = Rect(panel.transform);
        if (parent)
            rect.SetParent(parent, false);
        return rect;
    }

    private static RectTransform Rect(Transform transform) => transform.Cast<RectTransform>();

    private static void Position(RectTransform rect, float left, float bottom, float right, float top)
    {
        rect.anchorMin = new Vector2(left, bottom);
        rect.anchorMax = new Vector2(right, top);
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        rect.localScale = Vector3.one;
    }

    private sealed class RowControl
    {
        private readonly TMP_Text detail;
        private readonly Graphic idle;
        private readonly Graphic selected;
        private readonly Graphic outline;
        private readonly Button button;
        private TMP_Text valueLabel;
        private (string, string, bool, bool, bool, bool, string)? state;

        internal RowControl(RectTransform rect, TMP_Text label, TMP_Text detail, Graphic idle, Graphic selected,
            Graphic outline, Button button) =>
            (Rect, Label, this.detail, this.idle, this.selected, this.outline, this.button) =
            (rect, label, detail, idle, selected, outline, button);

        internal RectTransform Rect { get; }
        internal TMP_Text Label { get; }

        internal void Set(string label, string description, bool focus, bool check, bool actionable, bool wrap, string value = null)
        {
            var update = (label, description, focus, check, actionable, wrap, value);
            if (state == update)
                return;
            state = update;
            var hasDetails = !string.IsNullOrEmpty(description);
            button.interactable = actionable;
            idle.raycastTarget = actionable;
            selected.gameObject.SetActive(focus || check);
            outline.gameObject.SetActive(focus);
            Label.text = label;
            Label.alpha = actionable || wrap ? 1f : .52f;
            Label.enableWordWrapping = wrap;
            detail.text = description ?? "";
            detail.gameObject.SetActive(hasDetails);
            if (value != null && !valueLabel)
            {
                valueLabel = Object.Instantiate(detail, Rect, false);
                valueLabel.name = "Value";
                valueLabel.alignment = TextAlignmentOptions.Right;
                valueLabel.fontSize = 25;
                Position(NativeLibraryView.Rect(valueLabel.transform), .81f, 0f, .972f, 1f);
            }
            if (valueLabel)
            {
                valueLabel.text = value ?? "";
                valueLabel.gameObject.SetActive(value != null);
            }
            float right = value != null ? .80f : .97f;
            Position(NativeLibraryView.Rect(Label.transform), .028f, hasDetails ? .43f : 0f, right, 1f);
            Position(NativeLibraryView.Rect(detail.transform), .028f, 0f, right, .45f);
        }
    }
}
