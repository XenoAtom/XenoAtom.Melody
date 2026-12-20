using XenoAtom.Interop;

namespace XenoAtom.Melody.Graphics.Vulkan;

// The two swapchains share the same transfer/layout rules. Keep barrier construction separate
// from recording so layout/access/queue ownership decisions are regression-testable without a GPU.
internal static unsafe class VulkanImageSynchronization
{
    internal static (vulkan.VkPipelineStageFlags Stage, vulkan.VkAccessFlags Access) SourceScope(vulkan.VkImageLayout layout) =>
        layout == vulkan.VK_IMAGE_LAYOUT_UNDEFINED ? (vulkan.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, 0) :
        layout == vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL ? (vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT, vulkan.VK_ACCESS_TRANSFER_WRITE_BIT) :
        layout == vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL ? (vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT, vulkan.VK_ACCESS_TRANSFER_READ_BIT) :
        (vulkan.VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, vulkan.VK_ACCESS_MEMORY_READ_BIT | vulkan.VK_ACCESS_MEMORY_WRITE_BIT);

    internal static vulkan.VkImageMemoryBarrier CreateBarrier(
        vulkan.VkImage image, vulkan.VkImageLayout oldLayout, vulkan.VkImageLayout newLayout,
        uint sourceFamily = vulkan.VK_QUEUE_FAMILY_IGNORED, uint destinationFamily = vulkan.VK_QUEUE_FAMILY_IGNORED)
    {
        return new vulkan.VkImageMemoryBarrier
        {
            image = image,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = sourceFamily,
            dstQueueFamilyIndex = destinationFamily,
            srcAccessMask = sourceFamily == vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT ? 0 : SourceScope(oldLayout).Access,
            dstAccessMask = destinationFamily == vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT ? 0 :
                newLayout == vulkan.VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL ? vulkan.VK_ACCESS_TRANSFER_WRITE_BIT :
                newLayout == vulkan.VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL ? vulkan.VK_ACCESS_TRANSFER_READ_BIT :
                vulkan.VK_ACCESS_MEMORY_READ_BIT | vulkan.VK_ACCESS_MEMORY_WRITE_BIT,
            subresourceRange = new vulkan.VkImageSubresourceRange
            {
                aspectMask = vulkan.VK_IMAGE_ASPECT_COLOR_BIT,
                levelCount = 1,
                layerCount = 1,
            },
        };
    }

    internal static void Record(
        vulkan.VkCommandBuffer commandBuffer, vulkan.VkImage image,
        ref vulkan.VkImageLayout layout, vulkan.VkImageLayout newLayout,
        uint sourceFamily = vulkan.VK_QUEUE_FAMILY_IGNORED, uint destinationFamily = vulkan.VK_QUEUE_FAMILY_IGNORED)
    {
        var barrier = CreateBarrier(image, layout, newLayout, sourceFamily, destinationFamily);
        var srcStage = sourceFamily == vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT
            ? vulkan.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT : SourceScope(layout).Stage;
        var dstStage = destinationFamily == vulkan.VK_QUEUE_FAMILY_FOREIGN_EXT
            ? vulkan.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT
            : newLayout == vulkan.VK_IMAGE_LAYOUT_GENERAL
                ? vulkan.VK_PIPELINE_STAGE_ALL_COMMANDS_BIT : vulkan.VK_PIPELINE_STAGE_TRANSFER_BIT;
        vulkan.vkCmdPipelineBarrier(commandBuffer, srcStage, dstStage, 0, 0, null, 0, null, 1, &barrier);
        layout = newLayout;
    }
}
