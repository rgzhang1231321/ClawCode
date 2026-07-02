using System;
using System.Collections.Generic;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace ClawCode.Agents.Skills
{
    /// <summary>
    /// SKILL.md 的 frontmatter 解析器 —— 极度容错,格式不对也不抛,尽量把能读的读进来。
    /// </summary>
    /// <remarks>
    /// 设计原则(用户明确要求):"如果用户写的 md 文件格式不对,尽量不要报错,而是兼容进来"。
    /// 所以:
    ///   - 没有 frontmatter 分隔线 → 整个文件都当正文,元数据留空,name 由目录名兜底
    ///   - frontmatter YAML 解析失败 → 记 warning,正文照常返回,元数据留空
    ///   - name/description 用常见别名兼容(name / title)
    ///   - trigger 支持单数/复数、字符串/列表,字符串按中英文分隔符(、,，;;/ 空白)切分
    /// 用 YamlDotNet 的 RepresentationModel(YamlStream)而不是反序列化到强类型:
    ///   强类型反序列化对格式敏感(多个未知字段/类型不符就抛),RepresentationModel 是宽松的 DOM,
    ///   能拿到什么算什么,最契合"容错"目标。
    /// </remarks>
    public static class SkillFrontmatterParser
    {
        public sealed record ParseResult(
            string? Name,
            string? Description,
            IReadOnlyList<string> Triggers,
            IReadOnlyList<string> DeclaredTools,
            IReadOnlyDictionary<string, string> Frontmatter,
            string Body,
            IReadOnlyList<string> Warnings);

        // 触发词分隔符:中文顿号/逗号/分号 + 英文逗号/分号/斜杠 + 空白
        private static readonly char[] TriggerSeparators =
            { '、', '，', ',', '；', ';', '/', '|', '\n', '\r', '\t' };

        public static ParseResult Parse(string fileText)
        {
            var warnings = new List<string>();
            fileText ??= "";

            // 1) 拆 frontmatter 与正文:必须以 "---" 起始(允许前置空白行)
            var (yamlBlock, body, hadFrontmatter) = SplitFrontmatter(fileText);
            if (!hadFrontmatter)
            {
                // 没有 frontmatter —— 完全合法,只是没有元数据
                return new ParseResult(null, null,
                    Array.Empty<string>(), Array.Empty<string>(),
                    new Dictionary<string, string>(), body, warnings);
            }

            // 2) YAML 解析(宽松 DOM);失败只记 warning,不抛
            var flat = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var triggers = new List<string>();
            var declaredTools = new List<string>();
            string? name = null;
            string? description = null;

            try
            {
                var yaml = new YamlStream();
                using var reader = new System.IO.StringReader(yamlBlock);
                yaml.Load(reader);

                if (yaml.Documents.Count > 0 && yaml.Documents[0].RootNode is YamlMappingNode root)
                {
                    foreach (var entry in root.Children)
                    {
                        if (entry.Key is not YamlScalarNode keyNode || keyNode.Value is null)
                            continue;
                        var key = keyNode.Value.Trim();

                        // 收集所有标量键值进 flat(供 /skill 详情原样展示)
                        if (entry.Value is YamlScalarNode scalar && scalar.Value is not null)
                            flat[key] = scalar.Value;

                        switch (key.ToLowerInvariant())
                        {
                            case "name":
                            case "title":
                                name = AsScalar(entry.Value) ?? name;
                                break;
                            case "description":
                            case "desc":
                                description = AsScalar(entry.Value) ?? description;
                                break;
                            case "trigger":
                            case "triggers":
                                triggers.AddRange(AsStringList(entry.Value));
                                break;
                            case "tool":
                            case "tools":
                                declaredTools.AddRange(AsStringList(entry.Value));
                                break;
                        }
                    }
                }
                else if (yaml.Documents.Count > 0)
                {
                    warnings.Add("frontmatter 顶层不是键值映射,已忽略元数据");
                }
            }
            catch (Exception ex)
            {
                // YAML 语法错误 —— 容错:正文照常用,元数据留空,记 warning
                warnings.Add($"frontmatter YAML 解析失败,已忽略元数据: {ex.Message}");
            }

            return new ParseResult(
                Name: string.IsNullOrWhiteSpace(name) ? null : name!.Trim(),
                Description: description?.Trim(),
                Triggers: Dedupe(triggers),
                DeclaredTools: Dedupe(declaredTools),
                Frontmatter: flat,
                Body: body,
                Warnings: warnings);
        }

        // 拆分 "---\n...yaml...\n---\n正文";没有闭合 --- 时整体当正文
        private static (string yaml, string body, bool hadFrontmatter) SplitFrontmatter(string text)
        {
            // 统一换行,方便按行处理;去掉 UTF-8 BOM
            var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('﻿');
            var lines = normalized.Split('\n');

            // 找第一条非空行,必须是 "---" 才算 frontmatter 起始
            var i = 0;
            while (i < lines.Length && lines[i].Trim().Length == 0) i++;
            if (i >= lines.Length || lines[i].Trim() != "---")
                return ("", normalized, false);

            var start = i + 1;
            var end = -1;
            for (var j = start; j < lines.Length; j++)
            {
                var t = lines[j].Trim();
                if (t == "---" || t == "...")
                {
                    end = j;
                    break;
                }
            }
            if (end < 0)
            {
                // 有起始 --- 但没闭合 —— 容错:当作没有 frontmatter,整体做正文
                return ("", normalized, false);
            }

            var yaml = string.Join("\n", lines[start..end]);
            var body = end + 1 < lines.Length ? string.Join("\n", lines[(end + 1)..]) : "";
            return (yaml, body.TrimStart('\n'), true);
        }

        private static string? AsScalar(YamlNode node)
            => node is YamlScalarNode s ? s.Value : null;

        // 把 YAML 值转成字符串列表:
        //   - 列表节点 → 每个标量一项
        //   - 标量节点 → 按分隔符切(兼容 "a、b,c" 这种一行写多个)
        private static IEnumerable<string> AsStringList(YamlNode node)
        {
            var result = new List<string>();
            if (node is YamlSequenceNode seq)
            {
                foreach (var item in seq.Children)
                    if (item is YamlScalarNode s && !string.IsNullOrWhiteSpace(s.Value))
                        result.Add(s.Value.Trim());
            }
            else if (node is YamlScalarNode scalar && !string.IsNullOrWhiteSpace(scalar.Value))
            {
                foreach (var part in scalar.Value.Split(TriggerSeparators, StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = part.Trim();
                    if (p.Length > 0) result.Add(p);
                }
            }
            return result;
        }

        private static IReadOnlyList<string> Dedupe(List<string> items)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var it in items)
                if (seen.Add(it))
                    result.Add(it);
            return result;
        }
    }
}
