// Adapted from e621ng: no accounts, so the anonymous-blacklist filter is removed; findTags accepts an optional category.
import Provider from "@/components/autocomplete/Provider";
import { TagItem } from "@/components/autocomplete/Types";

export default class TagProvider extends Provider<TagItem> {
  public async search (query: string) {
    return Provider.clampSearchResults(query, TagProvider.findTags);
  }

  public render (item: TagItem, index: number = 0) {
    const li = super.render(item, index);

    // Set tag category class
    const link = li.querySelector("a");
    if (item.category !== undefined)
      link.classList.add(`tag-type-${item.category}`);

    // Add alias information
    if (item.antecedent) {
      const textNode = link.childNodes[0];

      const antecedentSpan = document.createElement("span");
      antecedentSpan.textContent = item.antecedent.replace(/_/g, " ");
      link.insertBefore(antecedentSpan, textNode);

      const arrowSpan = document.createElement("span");
      arrowSpan.textContent = " → ";
      link.insertBefore(arrowSpan, textNode);
    }

    return li;
  }


  /**
   * @param localOnly Only tags some post on this device carries (the posts search); otherwise every tag of the catalog.
   */
  public static async findTags (term: string, category?: number, localOnly = false): Promise<TagItem[]> {
    const params = new URLSearchParams({
      "search[name_matches]": term,
      "expiry": "7",
    });
    if (category !== undefined) params.set("search[category]", String(category));
    if (localOnly) params.set("search[local_only]", "true");

    try {
      const response = await fetch(`/tags/autocomplete.json?${params}`);
      const data: TagAPIResponse[] = await response.json();

      return data.map(tag => ({
        type: "tag" as const,
        name: tag.name,
        label: tag.name.replace(/_/g, " "),

        id: tag.id,
        post_count: tag.post_count,
        local_count: tag.local_count,

        category: tag.category,
        antecedent: tag.antecedent_name,
      }));
    } catch {
      console.error("Failed to fetch or parse autocomplete results");
      return [];
    }
  }
}

interface TagAPIResponse {
  id: number;
  name: string;
  post_count: number;
  local_count: number;
  category: number;
  antecedent_name: string | null;
}
