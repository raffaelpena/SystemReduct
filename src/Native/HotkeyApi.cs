using System;
using System.Runtime.InteropServices;

namespace SystemReduct.Native
{
    /// <summary>
    /// Wrapper Win32 (user32.dll) para atalhos globais de teclado (RegisterHotKey / UnregisterHotKey),
    /// permitindo acionar limpeza de RAM e troca de perfis mesmo com a janela minimizada na bandeja.
    /// </summary>
    public static class HotkeyApi
    {
        public const int WM_HOTKEY = 0x0312;

        // Modificadores de tecla
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_NOREPEAT = 0x4000;

        // Codigos de tecla virtual (VK)
        public const uint VK_M = 0x4D; // Ctrl+Alt+M -> Limpar RAM
        public const uint VK_G = 0x47; // Ctrl+Alt+G -> Alternar Modo Jogo
        public const uint VK_E = 0x45; // Ctrl+Alt+E -> Alternar Modo Economia

        // IDs internos dos atalhos
        public const int ID_CLEAN_RAM = 9001;
        public const int ID_TOGGLE_GAME_MODE = 9002;
        public const int ID_TOGGLE_ECO_MODE = 9003;

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
