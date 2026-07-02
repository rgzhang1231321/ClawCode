using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClawCode.Agents.Skills
{
    /// <summary>
    /// 技能扫描器 —— 遍历三个固定目录,解析 SKILL.md / skill.md,收集资产,按优先级合并。
    /// </summary>
    /// <remarks>
    /// 扫描目录(固定,不配):
    ///   1) &lt;workspaceRoot&gt;/.clawcode/skills       → ProjectLocal
    ///   2) ~/.clawcode/skills                        → UserGlobal
    ///   3) ~/.agents/skills                          → SharedAgents
    /// 不扫描子目录里的 .clawcode/skills(只在根目录查).
    /// 不访问 .claude 目录(用户明确要求)。
    /// 每个 skills 根目录,只取直接子目录(一级深度),每个子目录视为一个技能。
    /// 同名技能取最高优先级;低优先级版本记录为 shadowed,通过 /skill 详情可查看。
    /// 目录不存在的场景静默跳过(不等同于出错)。
    /// </remarks>
    public class SkillScanner
    {
        private readonly string _workspaceRoot;
        private readonly string _userProfile;

        public SkillScanner(
            string workspaceRoot,
            string userProfile)
        {
            _workspaceRoot = workspaceRoot;
            _userProfile = userProfile;
        }

        /// <summary>
        /// 返回三个扫描根目录(按优先级顺序)。
        /// </summary>
        public IReadOnlyList<SkillScanRoot> BuildScanRoots()
        {
            return new List<SkillScanRoot>
            {
                new SkillScanRoot(
                    SkillSourceKind.ProjectLocal,
                    Path.Combine(_workspaceRoot, ".clawcode", "skills")),
                new SkillScanRoot(
                    SkillSourceKind.UserGlobal,
                    Path.Combine(_userProfile, ".clawcode", "skills")),
                new SkillScanRoot(
                    SkillSourceKind.SharedAgents,
                    Path.Combine(_userProfile, ".agents", "skills")),
            };
        }

        /// <summary>
        /// 全量扫描 + 合并,返回最终技能列表(按优先级排序)。
        /// </summary>
        public IReadOnlyList<SkillDescriptor> ScanAll()
        {
            var roots = BuildScanRoots();
            // 按优先级从低到高遍历,以便高优先级覆盖低优先级
            var byName = new Dictionary<string, SkillDescriptor>(
                StringComparer.OrdinalIgnoreCase);

            // 先处理 SharedAgents → UserGlobal → ProjectLocal
            for (var i = roots.Count - 1; i >= 0; i--)
            {
                var root = roots[i];
                var skills = ScanRoot(root);
                foreach (var skill in skills)
                {
                    if (byName.TryGetValue(skill.Name, out var existing))
                    {
                        // 当前 skill 优先级 > existing → 替换,并将旧版移到 shadowed
                        if (skill.SourceKind < existing.SourceKind)
                        {
                            var shadowed = new List<ShadowedSkill>(existing.Shadowed)
                            {
                                new ShadowedSkill
                                {
                                    SourceKind = existing.SourceKind,
                                    SkillFilePath = existing.SkillFilePath,
                                }
                            };
                            byName[skill.Name] = skill with { Shadowed = skill.Shadowed.Concat(shadowed).ToList() };
                        }
                        else
                        {
                            // 当前 skill 优先级 <= existing → 只加到 shadowed 列表
                            var updated = existing with
                            {
                                Shadowed = existing.Shadowed.Append(
                                    new ShadowedSkill
                                    {
                                        SourceKind = root.Kind,
                                        SkillFilePath = skill.SkillFilePath,
                                    }).ToList()
                            };
                            byName[skill.Name] = updated;
                        }
                    }
                    else
                    {
                        byName[skill.Name] = skill;
                    }
                }
            }

            // 按优先级排序输出:ProjectLocal 在前
            return byName.Values
                .OrderBy(s => (int)s.SourceKind)
                .ToList();
        }

        /// <summary>
        /// 扫描一个 root 目录下的所有技能(只取一级子目录)。
        /// </summary>
        private IReadOnlyList<SkillDescriptor> ScanRoot(SkillScanRoot root)
        {
            var result = new List<SkillDescriptor>();
            if (!Directory.Exists(root.DirectoryPath))
                return result;

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(root.DirectoryPath))
                {
                    var skill = ScanSkillDir(subDir, root.Kind);
                    if (skill is not null)
                        result.Add(skill);
                }
            }
            catch
            {
                // 扫描根目录失败时静默跳过:技能目录缺权限/被占用不应影响主程序启动。
            }

            return result;
        }

        /// <summary>
        /// 扫描单个技能目录:查找 SKILL.md / skill.md,收集资产。
        /// 找不到 skill.md 则跳过此目录。
        /// </summary>
        private SkillDescriptor? ScanSkillDir(string dir, SkillSourceKind sourceKind)
        {
            // 1) 找 SKILL.md / skill.md(大小写不敏感)
            var skillFile = FindSkillFile(dir);
            if (skillFile is null)
                return null; // 不包含 SKILL.md 的目录跳过

            // 2) 读取 + 解析
            string raw;
            try
            {
                raw = File.ReadAllText(skillFile);
            }
            catch
            {
                // 读取失败(权限/占用)静默跳过该技能。
                return null;
            }

            var parsed = SkillFrontmatterParser.Parse(raw);

            // 3) 确定技能名:frontmatter name > 目录名
            var skillName = parsed.Name
                ?? Path.GetFileName(dir)
                ?? "unnamed";

            // 4) 收集资产(除 SKILL.md 外的所有文件)
            var assets = CollectAssets(dir, skillFile);

            // 5) 构造 descriptor
            return new SkillDescriptor
            {
                Name = skillName,
                Description = parsed.Description ?? "",
                Triggers = parsed.Triggers,
                SourceKind = sourceKind,
                SkillDirectory = dir,
                SkillFilePath = skillFile,
                BodyMarkdown = parsed.Body,
                Frontmatter = parsed.Frontmatter,
                Assets = assets,
                DeclaredTools = parsed.DeclaredTools,
                ParseWarnings = parsed.Warnings,
            };
        }

        private static string? FindSkillFile(string dir)
        {
            // 优先 SKILL.md,退到 skill.md(大小写不敏感用枚举)
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "SKILL.md"))
                    return f;
                foreach (var f in Directory.EnumerateFiles(dir, "skill.md"))
                    return f;
                // 再试试仅大小写不同的变体
                foreach (var f in Directory.EnumerateFiles(dir, "*.md"))
                    if (string.Equals(Path.GetFileName(f), "SKILL.md", StringComparison.OrdinalIgnoreCase))
                        return f;
            }
            catch { }
            return null;
        }

        private static IReadOnlyList<SkillAsset> CollectAssets(string dir, string skillFilePath)
        {
            var assets = new List<SkillAsset>();
            try
            {
                var skillFileName = Path.GetFileName(skillFilePath);
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    // 跳过 SKILL.md 自身
                    if (string.Equals(file, skillFilePath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var relativePath = Path.GetRelativePath(dir, file);
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    var kind = ClassifyAsset(ext);
                    try
                    {
                        var info = new FileInfo(file);
                        assets.Add(new SkillAsset
                        {
                            RelativePath = relativePath,
                            AbsolutePath = file,
                            Kind = kind,
                            SizeBytes = info.Length,
                        });
                    }
                    catch { }
                }
            }
            catch { }
            return assets;
        }

        private static SkillAssetKind ClassifyAsset(string ext) => ext switch
        {
            ".py" or ".js" or ".ts" or ".sh" or ".ps1" or ".bat" or ".cmd" or ".rb" or ".php" => SkillAssetKind.Script,
            ".md" or ".txt" or ".rst" or ".doc" or ".docx" or ".pdf" => SkillAssetKind.Document,
            ".json" or ".csv" or ".xlsx" or ".xls" or ".yaml" or ".yml" or ".xml" => SkillAssetKind.Data,
            _ => SkillAssetKind.Other,
        };
    }

    /// <summary>
    /// 一个扫描根目录的定义:来源类型 + 对应的文件系统路径。
    /// </summary>
    public sealed record SkillScanRoot(SkillSourceKind Kind, string DirectoryPath);
}