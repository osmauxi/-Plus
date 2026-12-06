using System;
using System.Collections.Generic;
using UnityEngine;

namespace ProjectGame.HotFix.Core.DebugTools
{
    /// <summary>
    /// Model层，负责注册和管理所有的GM调试指令数据
    /// </summary>
    public static class GMCommandRegistry
    {
        private static readonly Dictionary<string, List<DebugCommand>> _allCommands = new Dictionary<string, List<DebugCommand>>();

        public static void Register(string category, string name, Action callback)
        {
            if (!_allCommands.TryGetValue(category, out List<DebugCommand> list))
            {
                list = new List<DebugCommand>(5);
                _allCommands[category] = list;
            }

            if (list.Exists(c => c.Name == name))
            {
                Debug.LogWarning($"[GM] 重复注册了指令: {category} -> {name}");
                return;
            }

            list.Add(new DebugCommand(category, name, callback));
        }

        public static Dictionary<string, List<DebugCommand>> GetAllCommands() => _allCommands;

        public static List<DebugCommand> GetCommandsByCategory(string category) => _allCommands[category];
    }
}