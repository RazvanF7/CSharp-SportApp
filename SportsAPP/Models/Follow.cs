using System.ComponentModel.DataAnnotations;

namespace SportsAPP.Models
{
    public class Follow
    {
        [Key]
        public int Id { get; set; }

        [Required]
        public string FollowerId { get; set; }  // Cine urmareste

        [Required]
        public string FollowingId { get; set; }  // Cine este urmarit

        public DateTime FollowedAt { get; set; }

        // Navigation properties
        public virtual ApplicationUser? Follower { get; set; }
        public virtual ApplicationUser? Following { get; set; }
    }
}
