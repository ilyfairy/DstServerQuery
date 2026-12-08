using System.ComponentModel.DataAnnotations;

namespace DstServerQuery.EntityFrameworkCore.Model.Entities;

public abstract class ColorItem
{
    [Required, Key]
    public required string Name { get; set; }

    [Required]
    public required string Color { get; set; }
}

public class TagColorItem : ColorItem;