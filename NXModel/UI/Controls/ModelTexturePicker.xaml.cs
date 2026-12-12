using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace NXModel;

public partial class ModelTexturePicker : UserControl
{
    private ModelMaterials? _materials;
    private MeshPreview? _mesh;

    public ModelTexturePicker() => InitializeComponent();

    internal void Open(ModelMaterials materials, MeshPreview mesh)
    {
        var previous = Textures.SelectedItem as TextureChoice;
        _materials = materials;
        _mesh = mesh;
        var choices = new List<TextureChoice> { new("Default materials", null), new("Wireframe", null, Wireframe: true) };
        var duplicates = materials.Textures.GroupBy(texture => Path.GetFileName(texture.Path), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var texture in materials.Textures)
        {
            var name = Path.GetFileName(texture.Path);
            choices.Add(new(duplicates.Contains(name) ? texture.Path : name, texture));
        }
        Textures.ItemsSource = choices;
        Visibility = materials.Textures.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Textures.SelectedItem = materials.Textures.Length == 0 ? choices[1]
            : choices.Find(choice => previous is not null && choice.Name == previous.Name
                && choice.Texture?.Path == previous.Texture?.Path) ?? choices[0];
    }

    private void TextureChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_materials is not { } materials || Textures.SelectedItem is not TextureChoice choice) return;
        var images = new Dictionary<int, BitmapSource>();
        if (!choice.Wireframe)
        {
            foreach (var (slot, path) in materials.Defaults)
                if (Array.Find(materials.Textures, texture => texture.Path == path) is { } texture)
                    images[slot] = texture.Image;
            if (choice.Texture is { } selected)
                foreach (int slot in selected.Slots)
                    images[slot] = selected.Image;
        }
        _mesh?.SetTextures(images);
    }

    private sealed record TextureChoice(string Name, ModelTexture? Texture, bool Wireframe = false);
}
