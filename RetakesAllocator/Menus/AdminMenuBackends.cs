using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using RetakesAllocatorCore;
using CssChatMenu = CounterStrikeSharp.API.Modules.Menu.ChatMenu;
using CssMenuManager = CounterStrikeSharp.API.Modules.Menu.MenuManager;

namespace RetakesAllocator.Menus;

/// <summary>
/// One line of an admin menu page. <paramref name="Label"/> is a function because the text of a page
/// that stays open changes after a selection (a weapon goes from on to off).
/// </summary>
/// <param name="Stay">True: the page stays open and its labels are refreshed. False: OnSelect opens another page (or none).</param>
public sealed record AdminMenuItem(Func<string> Label, Action<CCSPlayerController> OnSelect, bool Stay = false);

public interface IAdminMenuBackend
{
    /// <summary>Shows one page. Called inside the player's language scope.</summary>
    /// <param name="back">Opens the parent page, or null on the first page.</param>
    /// <param name="reopen">Opens this same page again, for backends that cannot refresh a page in place.</param>
    void Open(CCSPlayerController player, string title, IReadOnlyList<AdminMenuItem> items,
        Action<CCSPlayerController>? back, Action<CCSPlayerController> reopen);
}

/// <summary>CounterStrikeSharp's own chat menu (!1 .. !9). Always available; the fallback.</summary>
public sealed class ChatAdminMenuBackend : IAdminMenuBackend
{
    public void Open(CCSPlayerController player, string title, IReadOnlyList<AdminMenuItem> items,
        Action<CCSPlayerController>? back, Action<CCSPlayerController> reopen)
    {
        var menu = new CssChatMenu(title);
        foreach (var item in items)
        {
            menu.AddMenuOption(item.Label(), (p, _) =>
            {
                using var scope = Translator.PlayerScope(p);
                item.OnSelect(p);
                if (item.Stay)
                {
                    reopen(p);
                }
            });
        }

        if (back is not null)
        {
            menu.AddMenuOption(Translator.Instance["admin_weapons.back"], (p, _) =>
            {
                using var scope = Translator.PlayerScope(p);
                back(p);
            });
        }

        CssMenuManager.OpenChatMenu(player, menu);
    }
}

/// <summary>
/// CS2MenuManager menus, in the style the player picked there (the same menus CS2-SimpleAdmin shows).
/// This is the only file that may touch CS2MenuManager types: the assembly comes from
/// addons/counterstrikesharp/shared and is resolved when a method here is first compiled, so the
/// caller can catch the failure and fall back to <see cref="ChatAdminMenuBackend"/> when it is missing.
/// Keep CS2MenuManager types out of fields and signatures for the same reason.
/// </summary>
public sealed class Cs2MenuManagerAdminMenuBackend : IAdminMenuBackend
{
    private readonly BasePlugin _plugin;

    public Cs2MenuManagerAdminMenuBackend(BasePlugin plugin)
    {
        _plugin = plugin;
    }

    public void Open(CCSPlayerController player, string title, IReadOnlyList<AdminMenuItem> items,
        Action<CCSPlayerController>? back, Action<CCSPlayerController> reopen)
    {
        // A chat menu left open (e.g. !guns) would react to the same number keys.
        CssMenuManager.CloseActiveMenu(player);

        var menu = Create(player, title);
        var options = new List<(CS2MenuManager.API.Class.ItemOption Option, AdminMenuItem Item)>(items.Count);
        foreach (var item in items)
        {
            var option = menu.AddItem(item.Label(), (p, _) =>
            {
                if (!item.Stay)
                {
                    // The menu closes itself after this callback; open the next page once it has.
                    Server.NextFrame(() =>
                    {
                        if (!p.IsValid)
                        {
                            return;
                        }

                        using var scope = Translator.PlayerScope(p);
                        item.OnSelect(p);
                    });
                    return;
                }

                using var langScope = Translator.PlayerScope(p);
                item.OnSelect(p);
                foreach (var (o, i) in options)
                {
                    o.Text = i.Label();
                }
            });
            option.PostSelectAction = item.Stay
                ? CS2MenuManager.API.Enum.PostSelectAction.Nothing
                : CS2MenuManager.API.Enum.PostSelectAction.Close;
            options.Add((option, item));
        }

        if (back is not null)
        {
            menu.PrevMenu = new BackActionMenu(title, _plugin, back);
        }

        menu.Display(player, 0);
    }

    /// <summary>Closes the menus this plugin still has open; their callbacks point into this plugin.</summary>
    public void CloseAll()
    {
        foreach (var player in Utilities.GetPlayers())
        {
            if (player.IsValid && !player.IsBot &&
                CS2MenuManager.API.Class.MenuManager.GetActiveMenu(player) is { } active &&
                ReferenceEquals(active.Menu.Plugin, _plugin))
            {
                CS2MenuManager.API.Class.MenuManager.CloseActiveMenu(player);
            }
        }
    }

    private CS2MenuManager.API.Class.BaseMenu Create(CCSPlayerController player, string title)
    {
        var type = CS2MenuManager.API.Class.MenuTypeManager.GetPlayerMenuType(player);
        if (type == typeof(CS2MenuManager.API.Menu.ChatMenu))
        {
            return new CS2MenuManager.API.Menu.ChatMenu(title, _plugin);
        }

        if (type == typeof(CS2MenuManager.API.Menu.ConsoleMenu))
        {
            return new CS2MenuManager.API.Menu.ConsoleMenu(title, _plugin);
        }

        // The WASD menu reads movement keys, which a dead or spectating admin does not send.
        if (type == typeof(CS2MenuManager.API.Menu.WasdMenu) && player.PawnIsAlive)
        {
            return new CS2MenuManager.API.Menu.WasdMenu(title, _plugin);
        }

        return new CS2MenuManager.API.Menu.CenterHtmlMenu(title, _plugin);
    }

    /// <summary>A "previous menu" that runs an action, so the menu's own back button rebuilds the parent page.</summary>
    private sealed class BackActionMenu(string title, BasePlugin plugin, Action<CCSPlayerController> back)
        : CS2MenuManager.API.Menu.ChatMenu(title, plugin)
    {
        public override void Display(CCSPlayerController player, int time) => Run(player);
        public override void DisplayAt(CCSPlayerController player, int firstItem, int time) => Run(player);

        private void Run(CCSPlayerController player)
        {
            using var scope = Translator.PlayerScope(player);
            back(player);
        }
    }
}
