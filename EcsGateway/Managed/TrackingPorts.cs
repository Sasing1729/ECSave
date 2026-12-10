namespace ECSave.EcsGateway.Managed
{
    internal interface ITickHandler
    {
        void Tick();
    }

    internal interface IBaseStateTick
    {
        void Tick();
    }
}
