using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Kingmaker.Blueprints.Root.Strings;
using Kingmaker.UI.Common;
using Kingmaker.UI.MVVM._PCView.Dialog.BookEvent;
using Kingmaker.UI.MVVM._VM.Dialog.BookEvent;
using UnityEngine.UI;
using WrathAccess.UI;
using WrathAccess.UI.Graph;

namespace WrathAccess.Screens
{
    /// <summary>The native character picker shared by book-event answers that require a party member.</summary>
    public sealed class BookEventCharacterScreen : Screen
    {
        private static readonly FieldInfo ConfirmButton =
            AccessTools.Field(typeof(BookEventChooseCharacterPCView), "m_ConfirmButton");
        private static readonly FieldInfo CloseButton =
            AccessTools.Field(typeof(BookEventChooseCharacterPCView), "m_CloseButton");

        public override string Key => "overlay.book_event_character";
        public override string ScreenName => UIStrings.Instance.SkillcheckTooltips.ChooseCharacter;
        public override int Layer => 16;
        public override bool Exclusive => true;
        public override bool IsActive() => Vm() != null;

        private static BookEventChooseCharacterVM Vm()
        {
            var book = BookEventScreen.Vm();
            return book != null && book.ChooseCharacterActive.Value ? book.BookEventChooseCharacter : null;
        }

        public override IEnumerable<ElementAction> GetActions()
        {
            yield return new ElementAction(ActionIds.Back, Message.Localized("ui", "action.cancel"),
                _ => Click(Vm(), CloseButton));
        }

        public override void Build(GraphBuilder b)
        {
            var vm = Vm();
            if (vm == null) return;

            var characters = vm.BookEventCharacters;
            b.BeginStop("characters");
            for (int i = 0; i < characters.Count; i++)
            {
                int index = i;
                var character = characters[i];
                var id = ControlId.Referenced(character, "book-character:" + index);
                var node = GraphNodes.ChoiceOption(
                    () => CharacterLabel(vm, character, index),
                    () => vm.SelectedIndex.Value == index,
                    () => Select(vm, character),
                    GraphNodes.Position(index + 1, characters.Count));
                node.SearchText = () => character.Unit.CharacterName;
                b.AddItem(id, node);
                if (vm.SelectedIndex.Value == index) b.SetStart(id);
            }

            b.BeginStop("actions");
            b.AddItem(ControlId.Structural("book-character:accept"), GraphNodes.Button(
                () => UIStrings.Instance.CommonTexts.Accept, () => Click(vm, ConfirmButton),
                () => vm.SelectedIndex.Value.HasValue, sound: null));
            b.AddItem(ControlId.Structural("book-character:cancel"), GraphNodes.Button(
                () => Loc.T("action.cancel"), () => Click(vm, CloseButton), sound: null));
        }

        private static string CharacterLabel(BookEventChooseCharacterVM vm, BookEventCharacterVM character, int index)
        {
            var parts = new List<string> { character.Unit.CharacterName };
            foreach (var block in vm.BookEventSkillsBlocks)
                parts.Add(block.SkillName + " " + UIUtility.AddSign(block.Skills[index].StatValue.Value));
            return string.Join(", ", parts);
        }

        private static BookEventChooseCharacterPCView View(BookEventChooseCharacterVM vm)
        {
            if (vm == null || !ReferenceEquals(vm, Vm())) return null;
            return UnityEngine.Object.FindObjectsOfType<BookEventChooseCharacterPCView>()
                .FirstOrDefault(view => view.isActiveAndEnabled && ReferenceEquals(view.GetViewModel(), vm));
        }

        private static void Select(BookEventChooseCharacterVM vm, BookEventCharacterVM character)
        {
            var view = View(vm);
            if (view == null) return;
            var portrait = view.GetComponentsInChildren<BookEventCharacterPCView>()
                .FirstOrDefault(item => ReferenceEquals(item.GetViewModel(), character));
            var toggle = portrait != null ? portrait.GetComponent<Toggle>() : null;
            if (toggle != null && toggle.isActiveAndEnabled && toggle.IsInteractable())
                toggle.isOn = true;
        }

        private static void Click(BookEventChooseCharacterVM vm, FieldInfo field)
        {
            var view = View(vm);
            // Use the native buttons so closing also runs the game's cleanup and fade.
            if (view != null && field?.GetValue(view) is Button button
                && button != null && button.isActiveAndEnabled && button.IsInteractable())
                button.onClick.Invoke();
        }
    }
}
