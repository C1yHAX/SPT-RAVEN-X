using System;
using System.Collections.Generic;
using RavenX.Configuration;
using RavenX.Extensions;
using JetBrains.Annotations;
using UnityEngine;
using UnityEngine.Rendering;
using EFT;

#nullable enable

namespace RavenX.Features;

[UsedImplicitly]
internal class Chams : ToggleFeature
{
	public override string Name => "chams";
	public override string Description => "Colour characters through walls.";

	public override bool Enabled { get; set; } = false;

	[ConfigurationProperty(Order = 30)]
	public float Opacity { get; set; } = 0.85f;

	[ConfigurationProperty(Order = 31)]
	public float MaximumDistance { get; set; } = 0f;

	[ConfigurationProperty(Order = 80)]
	public bool ShowCorpses { get; set; } = false;

	[ConfigurationProperty(Order = 81)]
	public Color CorpseColor { get; set; } = new(0.85f, 0.35f, 0.35f, 0.85f);

	[ConfigurationProperty(Order = 82)]
	public bool ShowLoot { get; set; } = false;

	[ConfigurationProperty(Order = 83)]
	public Color LootColor { get; set; } = new(0.30f, 0.85f, 0.90f, 0.85f);

	private const float RefreshInterval = 0.2f;
	private const string MaterialPrefix = "RavenCham";

	private readonly Dictionary<string, Style> _styles = new(StringComparer.OrdinalIgnoreCase);
	private readonly HashSet<string> _usedStyles = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<string> _staleStyles = [];
	private readonly HashSet<Material> _ownMaterials = [];

	private readonly Dictionary<Renderer, Material[]> _originals = [];
	private readonly HashSet<Renderer> _wanted = [];
	private readonly List<Renderer> _released = [];
	private readonly List<Renderer> _rendererBuffer = [];
	private readonly List<Material> _materialBuffer = [];

	private List<RoleSetting> _roleColors = [];
	private Dictionary<string, RoleSetting>? _roleIndex;
	private Shader? _shader;
	private float _nextRefresh;

	private sealed class Style
	{
		public Material Visible = null!;
		public Material Occluded = null!;
		public Material Always = null!;
		public Material[] Single = [];
		public readonly Dictionary<int, Material[]> Multi = [];
	}

	[ConfigurationProperty(Browsable = false)]
	public List<RoleSetting> RoleColors
	{
		get => _roleColors;
		set
		{
			_roleColors = value ?? [];
			_roleIndex = null;
		}
	}

	public RoleSetting RoleFor(string key) => RoleCatalog.Resolve(RoleColors, ref _roleIndex, key);

	protected override void UpdateWhenEnabled()
	{
		var state = GameState.Current;
		var player = state?.LocalPlayer;

		if (state == null || !player.IsValid())
		{
			RestoreAll();
			return;
		}

		if (player!.IsInventoryOpened)
		{
			RestoreAll();
			_nextRefresh = 0f;
			return;
		}

		if (!EnsureShader())
			return;

		if (Time.unscaledTime < _nextRefresh)
			return;

		_nextRefresh = Time.unscaledTime + RefreshInterval;
		Rebuild(state, player);
	}

	protected override void UpdateWhenDisabled()
	{
		ResetRuntime();
	}

	[UsedImplicitly]
	private void OnDestroy()
	{
		ResetRuntime();
	}

	private void Rebuild(GameStateSnapshot state, Player player)
	{
		_wanted.Clear();
		_usedStyles.Clear();
		var origin = player.Transform.position;

		foreach (var hostile in state.Hostiles)
		{
			if (hostile == null || !hostile.IsAlive() || TooFar(origin, hostile.Transform.position))
				continue;

			var roleKey = RoleCatalog.KeyOf(hostile);
			var role = RoleFor(roleKey);
			if (!role.Enabled)
				continue;

			var body = hostile.PlayerBody;
			if (body == null)
				continue;

			_rendererBuffer.Clear();

			try
			{
				body.GetRenderersNonAlloc(_rendererBuffer);
			}
			catch
			{
				continue;
			}

			Paint(StyleFor("player:" + roleKey, role.Visible, role.Occluded));
		}

		if (ShowCorpses || ShowLoot)
			PaintWorld(origin);

		_released.Clear();
		foreach (var renderer in _originals.Keys)
		{
			if (!_wanted.Contains(renderer))
				_released.Add(renderer);
		}

		foreach (var renderer in _released)
			Restore(renderer);

		RemoveUnusedStyles();
	}

	private void PaintWorld(Vector3 origin)
	{
		var world = Comfort.Common.Singleton<GameWorld>.Instance;
		if (world == null)
			return;

		var lootItems = world.LootItems;
		var count = lootItems.Count;

		for (var i = 0; i < count; i++)
		{
			var lootItem = lootItems.GetByIndex(i);
			if (!lootItem.IsValid())
				continue;

			var isCorpse = lootItem is EFT.Interactive.Corpse;
			if (isCorpse ? !ShowCorpses : !ShowLoot)
				continue;

			if (TooFar(origin, lootItem.transform.position))
				continue;

			var visible = isCorpse ? CorpseColor : LootColor;

			_rendererBuffer.Clear();
			lootItem.gameObject.GetComponentsInChildren(true, _rendererBuffer);
			Paint(StyleFor(isCorpse ? "world:corpse" : "world:loot", visible, RoleCatalog.OccludedFrom(visible)));
		}
	}

	private void Paint(Style style)
	{
		foreach (var renderer in _rendererBuffer)
		{
			if (renderer == null || renderer is not SkinnedMeshRenderer && renderer is not MeshRenderer)
				continue;

			if (!_wanted.Add(renderer))
				continue;

			var ours = HoldsOurs(renderer);

			if (!_originals.ContainsKey(renderer))
			{
				if (ours)
					continue;

				_originals[renderer] = renderer.sharedMaterials;
			}
			else if (!ours)
			{
				_originals[renderer] = renderer.sharedMaterials;
			}

			var materials = MaterialsFor(renderer, style);
			if (ours && Matches(materials))
				continue;

			renderer.sharedMaterials = materials;
			DestroyCopies();
		}
	}

	private bool HoldsOurs(Renderer renderer)
	{
		_materialBuffer.Clear();
		renderer.GetSharedMaterials(_materialBuffer);

		foreach (var material in _materialBuffer)
		{
			if (material != null && (_ownMaterials.Contains(material) || material.name.StartsWith(MaterialPrefix, StringComparison.Ordinal)))
				return true;
		}

		return false;
	}

	private bool Matches(Material[] materials)
	{
		if (_materialBuffer.Count != materials.Length)
			return false;

		for (var i = 0; i < materials.Length; i++)
		{
			if (!ReferenceEquals(_materialBuffer[i], materials[i]))
				return false;
		}

		return true;
	}

	private void DestroyCopies()
	{
		foreach (var material in _materialBuffer)
		{
			if (material != null && !_ownMaterials.Contains(material) && material.name.StartsWith(MaterialPrefix, StringComparison.Ordinal))
				UnityEngine.Object.Destroy(material);
		}

		_materialBuffer.Clear();
	}

	private static Material[] MaterialsFor(Renderer renderer, Style style)
	{
		var subMeshes = SubMeshCount(renderer);
		if (subMeshes <= 1)
			return style.Single;

		if (style.Multi.TryGetValue(subMeshes, out var materials))
			return materials;

		materials = new Material[subMeshes];
		for (var i = 0; i < subMeshes; i++)
			materials[i] = style.Always;

		style.Multi[subMeshes] = materials;
		return materials;
	}

	private void Restore(Renderer renderer)
	{
		if (!_originals.TryGetValue(renderer, out var original))
			return;

		_originals.Remove(renderer);

		if (renderer == null)
			return;

		_materialBuffer.Clear();
		renderer.GetSharedMaterials(_materialBuffer);
		renderer.sharedMaterials = original;
		DestroyCopies();
	}

	private void RestoreAll()
	{
		if (_originals.Count == 0)
			return;

		_released.Clear();
		_released.AddRange(_originals.Keys);

		foreach (var renderer in _released)
			Restore(renderer);
	}

	private void ResetRuntime()
	{
		RestoreAll();

		foreach (var style in _styles.Values)
			DestroyStyle(style);

		_styles.Clear();
		_usedStyles.Clear();
		_staleStyles.Clear();
		_ownMaterials.Clear();
		_originals.Clear();
		_wanted.Clear();
		_rendererBuffer.Clear();
		_materialBuffer.Clear();
		_nextRefresh = 0f;
	}

	private bool TooFar(Vector3 origin, Vector3 position)
	{
		return MaximumDistance > 0f && (position - origin).sqrMagnitude > MaximumDistance * MaximumDistance;
	}

	private bool EnsureShader()
	{
		_shader ??= Shader.Find("Hidden/Internal-Colored");
		return _shader != null;
	}

	private Style StyleFor(string key, Color visible, Color occluded)
	{
		_usedStyles.Add(key);

		visible.a = Opacity;
		occluded.a = Opacity;

		if (!_styles.TryGetValue(key, out var style))
		{
			style = new Style
			{
				Visible = CreateMaterial(_shader!, MaterialPrefix + "Visible:" + key, CompareFunction.LessEqual),
				Occluded = CreateMaterial(_shader!, MaterialPrefix + "Occluded:" + key, CompareFunction.Greater),
				Always = CreateMaterial(_shader!, MaterialPrefix + "Always:" + key, CompareFunction.Always)
			};

			style.Single = [style.Visible, style.Occluded];
			_ownMaterials.Add(style.Visible);
			_ownMaterials.Add(style.Occluded);
			_ownMaterials.Add(style.Always);
			_styles[key] = style;
		}

		style.Visible.color = visible;
		style.Occluded.color = occluded;
		style.Always.color = occluded;
		return style;
	}

	private void RemoveUnusedStyles()
	{
		_staleStyles.Clear();

		foreach (var key in _styles.Keys)
		{
			if (!_usedStyles.Contains(key))
				_staleStyles.Add(key);
		}

		foreach (var key in _staleStyles)
		{
			var style = _styles[key];
			_ownMaterials.Remove(style.Visible);
			_ownMaterials.Remove(style.Occluded);
			_ownMaterials.Remove(style.Always);
			DestroyStyle(style);
			_styles.Remove(key);
		}
	}

	private static void DestroyStyle(Style style)
	{
		if (style.Visible != null)
			UnityEngine.Object.Destroy(style.Visible);

		if (style.Occluded != null)
			UnityEngine.Object.Destroy(style.Occluded);

		if (style.Always != null)
			UnityEngine.Object.Destroy(style.Always);
	}

	private static Material CreateMaterial(Shader shader, string name, CompareFunction zTest)
	{
		var material = new Material(shader)
		{
			name = name,
			hideFlags = HideFlags.HideAndDontSave,
			renderQueue = 3000
		};

		material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
		material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
		material.SetInt("_Cull", (int)CullMode.Back);
		material.SetInt("_ZWrite", 0);
		material.SetInt("_ZTest", (int)zTest);
		return material;
	}

	private static int SubMeshCount(Renderer renderer)
	{
		if (renderer is SkinnedMeshRenderer skinned && skinned.sharedMesh != null)
			return skinned.sharedMesh.subMeshCount;

		if (renderer is MeshRenderer)
		{
			var filter = renderer.GetComponent<MeshFilter>();
			if (filter != null && filter.sharedMesh != null)
				return filter.sharedMesh.subMeshCount;
		}

		return 1;
	}
}
