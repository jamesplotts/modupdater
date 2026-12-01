using System;
using System.Collections;
using System.Reflection;
using TMPro;
using UI.Common;
using UI.Menu;
using UnityEngine;
using UnityEngine.UI;

namespace ModUpdater
{
    // Watches for the Main Menu and adds a "Mod Updates" button directly below "Mods".
    // Properly resizes NavigationController's frame and updates its StackFrame size so the menu
    // box fits all buttons both immediately and after returning from sub-menus.
    internal sealed class MainMenuHook : MonoBehaviour
    {
        private const string ButtonLabel = "Mod Updates";
        private const float PollInterval = 0.25f;

        private static readonly FieldInfo ButtonTransformField =
            typeof(SoftMenu).GetField("buttonTransform", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo BottomPaddingField =
            typeof(SoftMenu).GetField("bottomPadding", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly MethodInfo FitHeightMethod =
            typeof(SoftMenu).GetMethod("FitHeightToButtons", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo NavStackField =
            typeof(NavigationController).GetField("_stack", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo NavRectTransformField =
            typeof(NavigationController).GetField("_rectTransform", BindingFlags.Instance | BindingFlags.NonPublic);

        private MainMenu _hookedMenu;
        private GameObject _buttonObject;
        private float _nextCheck;

        private void Start()
        {
            TryAttach();
        }

        private void Update()
        {
            if (_hookedMenu != null && _buttonObject != null)
                return;
            if (Time.unscaledTime < _nextCheck)
                return;
            _nextCheck = Time.unscaledTime + PollInterval;
            TryAttach();
        }

        private void OnDestroy()
        {
            if (_buttonObject != null)
            {
                // Deactivate immediately so height recalculation excludes it before end-of-frame Destroy.
                _buttonObject.SetActive(false);
                Destroy(_buttonObject);
                _buttonObject = null;
            }

            if (_hookedMenu != null)
            {
                try { SyncMenuHeight(_hookedMenu); }
                catch { /* ignore on shutdown */ }
            }

            _hookedMenu = null;
        }

        private void TryAttach()
        {
            MainMenu menu = FindFirstObjectByType<MainMenu>(FindObjectsInactive.Include);
            if (menu == null)
                return;

            // Avoid duplicate injection if a previous marker somehow survived.
            ModUpdatesButtonMarker existing = menu.GetComponentInChildren<ModUpdatesButtonMarker>(true);
            if (existing != null)
            {
                _hookedMenu = menu;
                _buttonObject = existing.gameObject;
                SyncMenuHeight(menu);
                return;
            }

            RectTransform container = ButtonTransformField?.GetValue(menu) as RectTransform;
            int beforeCount = container != null ? container.childCount : -1;

            MainMenu capturedMenu = menu;
            menu.AddButton(ButtonLabel, () => OpenModUpdates(capturedMenu));

            GameObject added = null;
            if (container != null && container.childCount > beforeCount)
            {
                added = FindButtonByText(container, ButtonLabel);
                if (added != null)
                {
                    added.AddComponent<ModUpdatesButtonMarker>();
                    PlaceAfterModsButton(container, added.transform);
                }
            }

            SyncMenuHeight(menu);

            _hookedMenu = menu;
            _buttonObject = added;
            ModEntry.Log?.Info("ModUpdater: added 'Mod Updates' button to Main Menu.");
        }

        private static void SyncMenuHeight(MainMenu menu)
        {
            if (menu == null)
                return;

            RectTransform container = ButtonTransformField?.GetValue(menu) as RectTransform;
            if (container == null)
            {
                FitHeightMethod?.Invoke(menu, null);
                return;
            }

            float buttonHeight = ComputeButtonsHeight(container);
            container.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, buttonHeight);

            float bottomPadding = BottomPaddingField != null ? (float)BottomPaddingField.GetValue(menu) : 20f;
            float requiredHeight = -container.anchoredPosition.y + buttonHeight + bottomPadding;

            NavigationController nav = menu.NavigationController();
            if (nav == null)
            {
                // Menu hasn't been pushed onto NavigationController yet; set its own height so Push() captures it.
                menu.RectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, requiredHeight);
                return;
            }

            // Menu is already pushed onto NavigationController:
            // 1. Keep menu RectTransform cleanly stretched to fill the NavigationController container
            //    (SoftMenu.AddButton called FitHeightToButtons which alters sizeDelta on a stretched rect).
            RectTransform menuRt = menu.RectTransform;
            menuRt.anchorMin = Vector2.zero;
            menuRt.anchorMax = Vector2.one;
            menuRt.offsetMin = Vector2.zero;
            menuRt.offsetMax = Vector2.zero;

            // 2. Update the cached StackFrame.Size for MainMenu inside NavigationController._stack,
            //    and resize NavigationController._rectTransform if MainMenu is currently visible on top.
            bool isTop = UpdateNavStackSize(nav, menu, requiredHeight);
            if (isTop)
            {
                RectTransform navRt = NavRectTransformField?.GetValue(nav) as RectTransform ?? nav.GetComponent<RectTransform>();
                if (navRt != null)
                {
                    navRt.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, requiredHeight);
                    LayoutRebuilder.ForceRebuildLayoutImmediate(navRt);
                }
            }
        }

        private static float ComputeButtonsHeight(RectTransform container)
        {
            VerticalLayoutGroup vlg = container.GetComponent<VerticalLayoutGroup>();
            float height = vlg != null ? vlg.padding.vertical : 0f;
            float spacing = vlg != null ? vlg.spacing : 0f;

            int activeCount = 0;
            for (int i = 0; i < container.childCount; i++)
            {
                RectTransform child = container.GetChild(i) as RectTransform;
                if (child == null || !child.gameObject.activeSelf)
                    continue;
                height += child.rect.height;
                activeCount++;
            }

            if (activeCount > 1)
                height += spacing * (activeCount - 1);

            return height;
        }

        private static bool UpdateNavStackSize(NavigationController nav, INavigationView targetView, float newHeight)
        {
            if (NavStackField == null)
                return true;

            IList stack = NavStackField.GetValue(nav) as IList;
            if (stack == null || stack.Count == 0)
                return true;

            for (int i = 0; i < stack.Count; i++)
            {
                object frame = stack[i];
                if (frame == null)
                    continue;

                Type frameType = frame.GetType();
                FieldInfo viewField = frameType.GetField("NavigationView", BindingFlags.Public | BindingFlags.Instance);
                FieldInfo sizeField = frameType.GetField("Size", BindingFlags.Public | BindingFlags.Instance);
                if (viewField == null || sizeField == null)
                    continue;

                if (!ReferenceEquals(viewField.GetValue(frame), targetView))
                    continue;

                Vector2 oldSize = (Vector2)sizeField.GetValue(frame);
                Vector2 newSize = new Vector2(oldSize.x, newHeight);

                // StackFrame is a struct with readonly fields; box a copy and set Size via reflection,
                // or invoke its constructor.
                ConstructorInfo ctor = frameType.GetConstructor(new[] { typeof(INavigationView), typeof(Vector2) });
                object updatedFrame;
                if (ctor != null)
                {
                    updatedFrame = ctor.Invoke(new object[] { targetView, newSize });
                }
                else
                {
                    updatedFrame = frame;
                    sizeField.SetValue(updatedFrame, newSize);
                }

                stack[i] = updatedFrame;
                return i == stack.Count - 1;
            }

            return false;
        }

        private static GameObject FindButtonByText(Transform container, string label)
        {
            for (int i = container.childCount - 1; i >= 0; i--)
            {
                Transform child = container.GetChild(i);
                TMP_Text text = child.GetComponentInChildren<TMP_Text>(true);
                if (text != null && string.Equals(text.text, label, StringComparison.Ordinal))
                    return child.gameObject;
            }
            return null;
        }

        private static void PlaceAfterModsButton(Transform container, Transform addedButton)
        {
            for (int i = 0; i < container.childCount; i++)
            {
                Transform child = container.GetChild(i);
                if (child == addedButton)
                    continue;
                TMP_Text text = child.GetComponentInChildren<TMP_Text>(true);
                if (text != null && string.Equals(text.text, "Mods", StringComparison.OrdinalIgnoreCase))
                {
                    addedButton.SetSiblingIndex(i + 1);
                    return;
                }
            }
        }

        private static void OpenModUpdates(MainMenu menu)
        {
            try
            {
                NavigationController nav = menu.NavigationController();
                if (nav == null)
                {
                    ModEntry.Log?.Error("ModUpdater: could not find NavigationController on MainMenu.");
                    return;
                }
                ModUpdatesMenu panel = ModUpdatesMenu.CreatePanel();
                nav.Push(panel);
            }
            catch (Exception ex)
            {
                ModEntry.Log?.Error(ex, "ModUpdater: failed to open Mod Updates menu.");
            }
        }
    }

    internal sealed class ModUpdatesButtonMarker : MonoBehaviour
    {
    }
}
