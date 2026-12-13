using global::Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.FFXIV.Client.UI;
using OmenTools.Extensions;
using OmenTools.Interop.Game.Helpers;

namespace Gameplay.Dalamud.World;

public static class DutyDialogs
{
    private const uint AbandonDutyPromptAddonRowId = 2545;
		public static unsafe bool TryGetAddon(string name, out AtkUnitBase* addon)
		{
			addon = null;
			try
			{
				if (AddonHelper.TryGetByName<AtkUnitBase>(name, out var a) && a->IsAddonAndNodesReady())
				{
					addon = a;
					return true;
				}
			}
			catch { }
			return false;
		}

		public static unsafe bool TryGetSelectYesNo(out AtkUnitBase* addon)
		{
			addon = null;
			try
			{
				if (TryGetAddon("SelectYesno", out var a) && a->IsAddonAndNodesReady())
				{
					addon = a;
					return true;
				}
			}
			catch { }
			return false;
		}

		public static unsafe bool IsAbandonDutyConfirmationPrompt(AtkUnitBase* addon, out string error)
		{
			return IsConfirmationPromptForAddonRow(addon, AbandonDutyPromptAddonRowId, "abandon duty", out error);
		}

		public static unsafe bool IsConfirmationPromptForAddonRow(
			AtkUnitBase* addon,
			uint addonRowId,
			string promptKind,
			out string error)
		{
			error = string.Empty;
			try
			{
				if (addon == null || !addon->IsAddonAndNodesReady())
				{
					error = $"{promptKind} confirmation is not ready";
					return false;
				}

				var promptNode = ((AddonSelectYesno*)addon)->PromptText;
				var prompt = promptNode == null ? string.Empty : promptNode->NodeText.ExtractText();
				var expected = Service.DataManager
					.GetExcelSheet<Lumina.Excel.Sheets.Addon>()?
					.GetRow(addonRowId)
					.Text
					.ExtractText();
				var expectedPrefix = expected?
					.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.FirstOrDefault();
				if (string.IsNullOrWhiteSpace(expectedPrefix))
				{
					error = $"{promptKind} confirmation text row {addonRowId} is unavailable";
					return false;
				}

				var normalizedPrompt = string.Concat(prompt.Where(character => !char.IsWhiteSpace(character)));
				var normalizedExpected = string.Concat(expectedPrefix.Where(character => !char.IsWhiteSpace(character)));
				if (!normalizedPrompt.Contains(normalizedExpected, StringComparison.Ordinal))
				{
					error = $"unexpected confirmation prompt; expected Addon row {addonRowId}, actual: {prompt}";
					return false;
				}

				return true;
			}
			catch (Exception ex)
			{
				error = $"{promptKind} confirmation validation failed: {ex.Message}";
				return false;
			}
		}
}
