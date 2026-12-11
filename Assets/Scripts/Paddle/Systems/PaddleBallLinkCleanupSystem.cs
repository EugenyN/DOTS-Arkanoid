using Unity.Burst;
using Unity.Collections;
using Unity.Entities;

[UpdateInGroup(typeof(BallBlockPaddleSystemGroup), OrderFirst = true)]
public partial struct PaddleBallLinkCleanupSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        new PaddleBallLinkCleanupJob
        {
            BallDataLookup = SystemAPI.GetComponentLookup<BallData>(true)
        }.Schedule();
    }

    [BurstCompile]
    public partial struct PaddleBallLinkCleanupJob : IJobEntity
    {
        [ReadOnly] public ComponentLookup<BallData> BallDataLookup;

        private void Execute(ref DynamicBuffer<BallLink> links)
        {
            for (int i = links.Length - 1; i >= 0; i--)
                if (!BallDataLookup.HasComponent(links[i].Ball))
                    links.RemoveAtSwapBack(i);
        }
    }
}
