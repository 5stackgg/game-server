using FiveStack.Entities.Practice;

namespace FiveStack.Utilities;

// Where the camera is while a grenade flies, and while it moves on to film the
// bloom. Until the first bounce it rides the flown path a fixed way behind.
// After it, it makes for the furthest point of that path it has clear air to,
// and rests once it is near the grenade and can see it.
//
// hit: where something this wide (half its width, 0 for a line) stops on the
// way from one point to another, or null when the way is clear.
public class RenderChase
{
    // Room kept on every side, so a wall never fills or cuts into the picture.
    public const float Body = 8f;

    public const float SlowSpeed = 60f;
    public const int SlowTicks = 8;

    // The server draws nothing while it traces, and a long tick is a stutter in
    // the film. The route is laid as the grenade flies, this many points a tick;
    // one point is at most eleven traces, and flying takes less than one a tick.
    public const int PointsPerTick = 2;
    public const int MostTracesPerTick = (PointsPerTick * 11) + Looks + 4;

    private const float WallMargin = 12f;
    private const float WallRoom = 16f;
    private const float NodeEvery = 16f;
    private const float StandOff = 30f;
    private const float RestWithin = 160f;
    private const float TopSpeed = 900f;
    private const float SearchSpeed = 250f;
    private const float GlideSpeed = 650f;
    private const float GlidePerSecond = 1.54f;
    private const float PaceHalfLife = 0.07f;
    private const float LookHalfLife = 0.05f;
    private const float MostTurnPerTick = 6f;
    private const float Arrived = 4f;
    private const float SeenWithin = 8f;
    private const int HiddenTicks = 4;
    private const int Looks = 8;

    private readonly Func<Vec3, Vec3, float, Vec3?> _hit;

    private readonly List<Vec3> _path = new();
    private readonly List<float> _arc = new();

    // Every point has clear air to the one before it.
    private readonly List<Vec3> _route = new();
    private readonly List<float> _routeArc = new();
    private Vec3 _onPath;
    private float _onPathArc;
    private int _aim;

    private Vec3 _detachEye;
    private Vec3 _detachLook;
    private float _rise;
    private float _along;
    private Vec3 _velocity;

    // Kept as a way to face: a point close by swings round as the camera moves.
    private Vec3 _facing;
    private int _slow;
    private int _hidden;
    private bool _gliding;
    private int _traces;

    public Vec3 Eye { get; private set; }
    public Vec3 Look { get; private set; }
    public bool Bounced { get; private set; }

    // Since the grenade's last tick.
    public int Traces => _traces;

    public RenderChase(Vec3 release, Func<Vec3, Vec3, float, Vec3?> hit)
    {
        _hit = (from, to, half) =>
        {
            _traces++;
            return hit(from, to, half);
        };
        _path.Add(release);
        _arc.Add(0f);
        _onPath = release;
        StartAt(release, 0f);
    }

    /// <summary>
    /// Flies a small made-up throw and throws it away. The first run of all of
    /// this is far slower than the rest, and would fall in the middle of a take.
    /// </summary>
    public static void WarmUp(Vec3 at, Func<Vec3, Vec3, float, Vec3?> hit)
    {
        const float dt = 1f / RenderDirectorUtility.TickRate;
        var chase = new RenderChase(at, hit);

        chase.Detach(at, at + new Vec3(100f, 0f, 0f));

        for (int tick = 1; tick <= 60; tick++)
        {
            chase.Flew(at + new Vec3(tick * 6f, 0f, tick < 30 ? tick : 60 - tick));
            chase.Step(tick * dt, tick > 30, dt);
        }

        chase.GlideTo(at + new Vec3(0f, 200f, 60f), at + new Vec3(300f, 0f, 48f));

        for (int tick = 0; tick < 10; tick++)
        {
            chase.Glide(at, dt);
        }
    }

    public void Flew(Vec3 at)
    {
        float moved = (at - _path[^1]).Length();

        _slow = moved * RenderDirectorUtility.TickRate < SlowSpeed ? _slow + 1 : 0;
        _arc.Add(_arc[^1] + moved);
        _path.Add(at);
        _traces = 0;

        // Once it is on its way to the bloom, or cut there, it goes nowhere else.
        if (!_gliding)
        {
            ExtendRoute(PointsPerTick);
        }
    }

    public void Detach(Vec3 eye, Vec3 look)
    {
        Eye = eye;
        Look = look;
        _detachEye = eye;
        _detachLook = look;
        _rise = 0f;
        _along = 0f;
        _velocity = default;
        _facing = (look - eye).Normalized();
    }

    public void Step(float sinceDetach, bool bounced, float dt)
    {
        if (!bounced && !Bounced)
        {
            Ride(sinceDetach, dt);
            return;
        }

        if (!Bounced)
        {
            Bounced = true;
            JoinRoute();
        }

        Pursue(dt);
    }

    private void Ride(float since, float dt)
    {
        Vec3 before = Eye;

        _along = RenderDirectorUtility.ChaseArc(_arc[^1], since);
        Vec3 onPath = RenderDirectorUtility.PointAlong(_path, _arc, _along);
        float rise =
            RenderDirectorUtility.ChaseHeight
            * RenderDirectorUtility.Ease(since / RenderDirectorUtility.ChaseCatchUpSeconds);

        _rise = RenderDirectorUtility
            .Approach(
                new Vec3(0f, 0f, _rise),
                new Vec3(0f, 0f, Rise(onPath, rise)),
                dt,
                RenderDirectorUtility.ChaseRiseHalfLife
            )
            .z;

        float handOff = RenderDirectorUtility.Ease(since / RenderDirectorUtility.DetachHandOffSeconds);

        Eye = RenderDirectorUtility.Lerp(_detachEye, onPath + new Vec3(0f, 0f, _rise), handOff);
        Look = RenderDirectorUtility.Lerp(_detachLook, _path[^1], handOff);
        _velocity = (Eye - before) * (1f / dt);
        _facing = (Look - Eye).Normalized();
    }

    private void Pursue(float dt)
    {
        Vec3 grenade = _path[^1];
        bool seen = Sees(grenade);
        float distance = (grenade - Eye).Length();
        int last = _aim;

        while (last + 1 < _route.Count && _routeArc[last + 1] <= _arc[^1] - StandOff)
        {
            last++;
        }

        AimAhead(last);

        float want;

        if (!seen)
        {
            want = MathF.Max(SearchSpeed, (_arc[^1] - _routeArc[_aim] + (_route[_aim] - Eye).Length()) * 6f);
        }
        else if (_slow >= SlowTicks && distance <= RestWithin)
        {
            want = 0f;
        }
        else
        {
            want = MathF.Max(0f, distance - RenderDirectorUtility.ChaseDistance) * 8f;
        }

        Move(MathF.Min(want, TopSpeed), dt);

        // A wire between the two for a tick is not a reason to look away.
        _hidden = seen ? 0 : _hidden + 1;
        Vec3 ahead = _route[Math.Min(_aim + 3, _route.Count - 1)];
        bool lookAhead = _hidden >= HiddenTicks && (ahead - Eye).Length() > StandOff;

        TurnTo(lookAhead ? ahead : grenade, dt);
    }

    /// <summary>
    /// Lays the way from where the camera is to the bloom's vantage: along what
    /// is left of the path, up over the landing, then out to the vantage. False
    /// when there is no clear way.
    /// </summary>
    public bool GlideTo(Vec3 vantage, Vec3 look)
    {
        _gliding = true;

        if (Open(Eye, vantage, Body))
        {
            StartAt(Eye, _arc[^1]);
            Add(vantage, _arc[^1]);
            _aim = 1;
            return true;
        }

        if (!Bounced)
        {
            JoinRoute();
        }

        ExtendRoute(int.MaxValue);
        AddFromPath(_path[^1], _arc[^1]);

        if (!Open(_route[^1], look, 0f) || !Open(look, vantage, 0f))
        {
            return false;
        }

        for (int step = 0; step <= Looks; step++)
        {
            Add(RenderDirectorUtility.Lerp(look, vantage, step / (float)Looks), _arc[^1]);
        }

        return true;
    }

    public void CutTo(Vec3 vantage, Vec3 look)
    {
        StartAt(vantage, _arc[^1]);
        Eye = vantage;
        Look = look;
        _velocity = default;
        _facing = (look - vantage).Normalized();
        _gliding = true;
    }

    public void Glide(Vec3 look, float dt)
    {
        if (!_gliding)
        {
            return;
        }

        _traces = 0;

        AimAhead(_route.Count - 1);

        float left = (_route[_aim] - Eye).Length();

        Move(_aim == _route.Count - 1 ? left * GlidePerSecond : GlideSpeed, dt);
        TurnTo(look, dt);
    }

    private void AimAhead(int last)
    {
        int ahead = last - _aim;

        for (int look = 0; look < Looks && ahead > 0; look++)
        {
            int candidate = last - (ahead * look / Looks);

            if (candidate <= _aim)
            {
                break;
            }

            if (Open(Eye, _route[candidate], Body))
            {
                _aim = candidate;
                return;
            }
        }

        if (_aim < last && (_route[_aim] - Eye).Length() <= Arrived)
        {
            _aim++;
        }
    }

    private void Move(float speed, float dt)
    {
        Vec3 way = _route[_aim] - Eye;
        float left = way.Length();
        Vec3 straight = way.Normalized() * MathF.Min(speed, left / dt);

        _velocity = RenderDirectorUtility.Approach(_velocity, straight, dt, PaceHalfLife);

        Vec3 next = Eye + (_velocity * dt);
        Vec3 beyond = next + (_velocity.Normalized() * Body);

        // Carried off the line by its own pace: only as far as there is room,
        // and never to where the point it is making for is out of reach.
        if (!Open(Eye, beyond, 0f) || !Open(next, _route[_aim], 0f))
        {
            _velocity = way.Normalized() * MathF.Min(MathF.Min(speed, _velocity.Length()), left / dt);
            next = Eye + (_velocity * dt);
        }

        Eye = next;
    }

    private void TurnTo(Vec3 target, float dt)
    {
        Vec3 to = target - Eye;
        float distance = to.Length();

        if (distance <= 1f)
        {
            Look = Eye + (_facing * RenderDirectorUtility.ChaseDistance);
            return;
        }

        Vec3 toward = to * (1f / distance);
        float angle = MathF.Acos(Math.Clamp(_facing.Dot(toward), -1f, 1f)) * 180f / MathF.PI;

        if (angle < 0.01f)
        {
            _facing = toward;
            Look = target;
            return;
        }

        float turn = MathF.Min(angle * (1f - MathF.Pow(0.5f, dt / LookHalfLife)), MostTurnPerTick);
        Vec3 side = toward - (_facing * _facing.Dot(toward));

        if (side.Length() < 0.001f)
        {
            side = new Vec3(-_facing.y, _facing.x, 0.001f);
        }

        float radians = turn * MathF.PI / 180f;

        _facing = ((_facing * MathF.Cos(radians)) + (side.Normalized() * MathF.Sin(radians))).Normalized();
        Look = Eye + (_facing * distance);
    }

    // From riding the path onto the points laid along it.
    private void JoinRoute()
    {
        int next = _routeArc.FindIndex(arc => arc >= _along);

        if (next < 0)
        {
            next = _route.Count - 1;
        }

        if (!Open(Eye, _route[next], 0f))
        {
            float arc = _routeArc[next];

            _route.InsertRange(
                next,
                new[]
                {
                    RenderDirectorUtility.PointAlong(_path, _arc, _along),
                    RenderDirectorUtility.PointAlong(_path, _arc, arc),
                }
            );
            _routeArc.InsertRange(next, new[] { _along, arc });
        }

        _aim = next;
    }

    private void StartAt(Vec3 point, float arc)
    {
        _route.Clear();
        _routeArc.Clear();
        _aim = 0;
        Add(point, arc);
    }

    private void Add(Vec3 point, float arc)
    {
        _route.Add(point);
        _routeArc.Add(arc);
    }

    private void ExtendRoute(int points)
    {
        for (int laid = 0; laid < points && _onPathArc + NodeEvery <= _arc[^1]; laid++)
        {
            float arc = _onPathArc + NodeEvery;

            AddFromPath(RenderDirectorUtility.PointAlong(_path, _arc, arc), arc);
        }
    }

    private void AddFromPath(Vec3 onPath, float arc)
    {
        Vec3 lifted = OffTheWalls(onPath);

        if (!Open(_route[^1], lifted, 0f))
        {
            Add(_onPath, _onPathArc);
            Add(onPath, arc);
        }

        Add(lifted, arc);
        _onPath = onPath;
        _onPathArc = arc;
    }

    private Vec3 OffTheWalls(Vec3 point)
    {
        Vec3 raised = point + new Vec3(0f, 0f, Rise(point, RenderDirectorUtility.ChaseHeight));
        var push = new Vec3(0f, 0f, 0f);

        for (int bearing = 0; bearing < 360; bearing += 45)
        {
            Vec3 toward = RenderDirectorUtility.Forward(0f, bearing);
            Vec3? wall = _hit(raised, raised + (toward * WallRoom), 0f);

            if (wall != null)
            {
                push -= toward * (WallRoom - (wall.Value - raised).Length());
            }
        }

        if (push.Length() > WallRoom)
        {
            push = push.Normalized() * WallRoom;
        }

        Vec3 moved = raised + push;

        return Open(raised, moved, 0f) ? moved : raised;
    }

    private float Rise(Vec3 point, float height)
    {
        Vec3 above = point + new Vec3(0f, 0f, height);

        return MathF.Max(
            0f,
            RenderDirectorUtility.Unobstructed(point, above, _hit(point, above, 0f), WallMargin).z - point.z
        );
    }

    private bool Sees(Vec3 point)
    {
        Vec3? hit = _hit(Eye, point, 0f);

        return hit == null || (hit.Value - point).Length() <= SeenWithin;
    }

    private bool Open(Vec3 from, Vec3 to, float half)
    {
        return _hit(from, to, half) == null;
    }
}
