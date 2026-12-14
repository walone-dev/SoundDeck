using System;
using System.Runtime.Serialization;

namespace SoundDeck.Core.Models
{
    [DataContract]
    public class SoundCategory
    {
        public const string AllCategoryId = "__all__";
        public const string FavoritesCategoryId = "__favorites__";
        public const string DefaultCategoryId = "default";

        [DataMember]
        public string Id { get; set; }

        [DataMember]
        public string Name { get; set; }

        [DataMember]
        public int SortOrder { get; set; }

        public bool IsSystem { get; set; }

        [IgnoreDataMember]
        public int SoundCount { get; set; }

        [IgnoreDataMember]
        public string DisplayNameWithCount
        {
            get { return string.Format("{0} ({1})", Name, SoundCount); }
        }

        public SoundCategory()
        {
            Id = Guid.NewGuid().ToString("N");
            Name = string.Empty;
        }
    }
}
